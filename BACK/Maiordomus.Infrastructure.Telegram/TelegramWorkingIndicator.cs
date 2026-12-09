using System.Globalization;
using System.Runtime.CompilerServices;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.IsPromptInFlight;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Shows the user that the assistant is working on a prompt: a Telegram draft (<c>sendMessageDraft</c>) in the
/// assistant's topic, or the chat itself, refreshed every <see cref="DraftRefresh"/> while the prompt is in flight. The
/// first draft is Telegram's own "Thinking…" placeholder; every later one shows the current label ("Thinking…", or the
/// progress label of <see cref="ShowProgressAsync"/>, which stays until the next one) and the time since the prompt was
/// sent, so it visibly advances. Where drafts are refused it shows "typing…" instead, refreshed every
/// <see cref="TypingRefresh"/>. One indicator per chat: a new prompt replaces the previous one. It ends when the prompt is
/// no longer in flight (checked before every refresh), on <see cref="StopAsync"/>, or <see cref="MaxDuration"/> after the
/// prompt was last sent. The draft may offer Telegram's Stop button (the agent can cancel the prompt); "typing…" shows
/// neither. A courtesy: a failed refresh is logged (once per run) and retried after a back-off, and nothing reaches the
/// caller. A singleton.
/// </summary>
public sealed class TelegramWorkingIndicator(
    ITelegramApi telegram,
    IServiceScopeFactory scopes,
    TimeProvider time,
    TelegramBackgroundWork background,
    ILogger<TelegramWorkingIndicator> logger,
    TelegramTopics? topics = null,
    TelegramHealth? health = null)
{
    /// <summary>A draft lives about 30 s; it is sent again well before.</summary>
    public static readonly TimeSpan DraftRefresh = TimeSpan.FromSeconds(20);

    /// <summary>"typing…" lasts about 5 s.</summary>
    public static readonly TimeSpan TypingRefresh = TimeSpan.FromSeconds(4);

    /// <summary>Progress drafts go out at most this often per chat; labels arriving meanwhile are coalesced to the latest.</summary>
    public static readonly TimeSpan ProgressThrottle = TimeSpan.FromSeconds(2);

    /// <summary>The wait after a failed refresh, doubled on each further failure up to <see cref="DraftRefresh"/>.</summary>
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The shortest wait between refreshes, whatever was computed (a <c>retry_after</c> of 0, or one that ran out while the
    /// call was still going), so the loop never spins or hands the timer a negative wait.
    /// </summary>
    public static readonly TimeSpan MinimumWait = TimeSpan.FromSeconds(1);

    /// <summary>Separates the label from the elapsed time in the draft.</summary>
    public const string ElapsedSeparator = " · ";

    /// <summary>Never longer than a prompt may stay in flight, counted from its latest dispatch.</summary>
    public static TimeSpan MaxDuration => GetNextPendingPromptHandler.InFlightTimeout;

    private readonly Lock _gate = new();
    private readonly Dictionary<long, Run> _runs = [];

    /// <summary>
    /// Per chat, the prompt last started and when it was first: a prompt sent again after its indicator stopped (its
    /// agent reconnected) keeps counting from its first dispatch. One entry per chat, replaced by the next prompt.
    /// </summary>
    private readonly Dictionary<long, (Guid PromptId, DateTimeOffset StartedAt)> _firstStarts = [];

    private readonly TelegramHealth _health = health ?? new TelegramHealth(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<TelegramHealth>.Instance);

    /// <summary>
    /// Starts the indicator of <paramref name="promptId"/> on the chat; returns at once. When it already runs (the prompt
    /// was sent again) its <see cref="MaxDuration"/> counts from now, and <paramref name="canStop"/> true is applied: the
    /// Stop button shows from the next refresh on. The elapsed time counts from the prompt's first start on this chat,
    /// also when its indicator was stopped in between.
    /// </summary>
    public void Start(Guid userId, long chatId, Guid promptId, bool canStop = false)
    {
        var now = time.GetUtcNow();
        Run? previous;
        Run run;
        lock (_gate)
        {
            var startedAt = _firstStarts.TryGetValue(chatId, out var first) && first.PromptId == promptId ? first.StartedAt : now;
            _firstStarts[chatId] = (promptId, startedAt);
            run = new Run(userId, promptId, startedAt, now + MaxDuration) { CanStop = canStop };
            if (_runs.TryGetValue(chatId, out previous) && previous.PromptId == promptId)
            {
                previous.Until = now + MaxDuration;
                if (canStop)
                {
                    previous.CanStop = true;
                }

                return;
            }

            _runs[chatId] = run;
        }

        previous?.Cancel();
        background.Run(() => LoopAsync(chatId, run));
    }

    /// <summary>
    /// How long <see cref="StopAsync"/> waits for a draft or typing call in progress before aborting it, on the injected
    /// clock: it bounds a stalled HTTP call.
    /// </summary>
    public TimeSpan StopWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Ends the chat's indicator (only when it shows <paramref name="promptId"/>, if given). Once this returns no
    /// draft or typing of it will be started; one in progress either finished or, after <see cref="StopWait"/>, was
    /// aborted. Never throws and never waits longer than <see cref="StopWait"/>.
    /// </summary>
    public async Task StopAsync(long chatId, Guid? promptId = null)
    {
        Run? run;
        lock (_gate)
        {
            if (!_runs.TryGetValue(chatId, out run) || (promptId is { } id && run.PromptId != id))
            {
                return;
            }

            _runs.Remove(chatId);
        }

        await run.StopAsync(StopWait, time);
    }

    /// <summary>
    /// Shows <paramref name="label"/> on the chat's indicator of <paramref name="promptId"/>: sent at once when the draft
    /// is already showing and none went out in the last <see cref="ProgressThrottle"/>, else as soon as that window ends
    /// (only the latest label then); it stays on every later refresh. Nothing when the indicator shows another prompt, is
    /// stopped or fell back to typing. Never sends after <see cref="StopAsync"/> of that prompt returned; never throws.
    /// </summary>
    public async Task ShowProgressAsync(long chatId, Guid promptId, string label)
    {
        Run? run;
        lock (_gate)
        {
            if (!_runs.TryGetValue(chatId, out run) || run.PromptId != promptId)
            {
                return;
            }
        }

        run.Label = label;
        await SendProgressAsync(chatId, run);
    }

    /// <summary>
    /// The user and prompt of the chat's running indicator when its draft id is <paramref name="draftId"/> (a Stop
    /// pressed on it), else null.
    /// </summary>
    public (Guid UserId, Guid PromptId)? FindByDraft(long chatId, long draftId)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(chatId, out var run) && !run.Stopped && DraftId(run.PromptId) == draftId
                ? (run.UserId, run.PromptId)
                : null;
        }
    }

    /// <summary>A stable non-zero draft id per prompt, so each refresh updates the same draft.</summary>
    public static int DraftId(Guid promptId)
    {
        var id = BitConverter.ToInt32(promptId.ToByteArray(), 0) & int.MaxValue;
        return id == 0 ? 1 : id;
    }

    /// <summary>
    /// The draft's text: empty (Telegram's animated "Thinking…") for the very first draft, else the label, or
    /// <see cref="TelegramBotTexts.Thinking"/> before any, and the elapsed time, e.g. <c>🔧 Working… · 1:40</c>.
    /// </summary>
    public static string DraftText(string? label, TimeSpan elapsed) =>
        label is null && elapsed < TimeSpan.FromSeconds(1)
            ? string.Empty
            : (label ?? TelegramBotTexts.Thinking) + ElapsedSeparator + FormatElapsed(elapsed);

    /// <summary>Minutes and seconds, <c>m:ss</c> (a prompt stays in flight 10 minutes at most).</summary>
    public static string FormatElapsed(TimeSpan elapsed)
    {
        var whole = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)whole.TotalMinutes}:{whole.Seconds:00}");
    }

    private async Task LoopAsync(long chatId, Run run)
    {
        var ct = run.Cancellation.Token;
        var failures = 0;
        try
        {
            while (time.GetUtcNow() < run.Until)
            {
                TimeSpan? next;
                try
                {
                    next = await RefreshAsync(chatId, run, ct);
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // A database check, the topic lookup or Telegram failed (an HTTP timeout included): the next tick tries again.
                    failures++;
                    LogFailure(run, ex, chatId);
                    next = Backoff(failures);
                }

                var left = run.Until - time.GetUtcNow();
                if (next is not { } wait || left <= TimeSpan.Zero)
                {
                    return;
                }

                wait = wait < MinimumWait ? MinimumWait : wait;
                await Task.Delay(wait < left ? wait : left, time, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped or replaced.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The working indicator of Telegram chat {ChatId} failed.", chatId);
        }
        finally
        {
            lock (_gate)
            {
                if (_runs.TryGetValue(chatId, out var current) && ReferenceEquals(current, run))
                {
                    _runs.Remove(chatId);
                }
            }
        }
    }

    /// <summary>One refresh; returns the wait until the next one, or null when the indicator is done.</summary>
    private async Task<TimeSpan?> RefreshAsync(long chatId, Run run, CancellationToken ct)
    {
        // Sending happens under the run's lock, so StopAsync can wait for a send in progress to finish.
        await run.Sending.WaitAsync(ct);
        try
        {
            if (run.Stopped || !await InFlightAsync(run.UserId, run.PromptId, ct))
            {
                return null;
            }

            // Looked up until it succeeds once: a failed lookup is retried on the next tick.
            run.Thread ??= new StrongBox<int?>(await AssistantThreadAsync(run.UserId, chatId, ct));
            var thread = run.Thread.Value;
            if (_health.Remaining is var blocked && blocked > TimeSpan.Zero)
            {
                // Flood control (from any request of the bot): neither draft nor typing until Telegram's wait is over.
                return AtLeastMinimum(blocked);
            }

            if (run.UseDraft)
            {
                switch (await TrySendDraftAsync(chatId, run, thread, ct))
                {
                    case DraftOutcome.Sent:
                        return DraftRefresh;
                    case DraftOutcome.RateLimited:
                        return AtLeastMinimum(_health.Remaining);
                }
            }

            // Stopped while the draft was failing: nothing more may reach the chat.
            if (run.Stopped)
            {
                return null;
            }

            try
            {
                await telegram.SendTypingAsync(chatId, thread, ct);
                _health.Reachable();
                return TypingRefresh;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && TelegramFailures.RetryAfterOf(ex) is { } retryAfter)
            {
                _health.Reachable();
                _health.Block(retryAfter);
                logger.LogInformation("Telegram rate-limited typing in chat {ChatId}; next refresh in {RetryAfter}.", chatId, retryAfter);
                return AtLeastMinimum(_health.Remaining);
            }
        }
        finally
        {
            run.Sending.Release();
        }
    }

    /// <summary>
    /// Sends the run's label at once, or schedules it for when <see cref="ProgressThrottle"/> since the last draft is over.
    /// </summary>
    private async Task SendProgressAsync(long chatId, Run run)
    {
        var ct = run.Cancellation.Token;
        try
        {
            await run.Sending.WaitAsync(ct);
            try
            {
                // Before the loop's first draft there is nothing to update: that draft already carries the label. A label
                // already showing needs no draft of its own; the refresh moves its time on.
                if (run.Stopped || run.Thread is not { } thread || !run.UseDraft || run.Label == run.ShownLabel)
                {
                    return;
                }

                if (_health.Remaining > TimeSpan.Zero)
                {
                    // Flood control: the next refresh carries the label.
                    return;
                }

                var wait = run.LastDraftAt + ProgressThrottle - time.GetUtcNow();
                if (wait > TimeSpan.Zero)
                {
                    ScheduleProgress(chatId, run, wait);
                    return;
                }

                if (!await InFlightAsync(run.UserId, run.PromptId, ct))
                {
                    return;
                }

                await TrySendDraftAsync(chatId, run, thread.Value, ct);
            }
            finally
            {
                run.Sending.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped or replaced meanwhile.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Showing progress on Telegram chat {ChatId} failed.", chatId);
        }
    }

    /// <summary>One pending progress send per run; when it fires it sends the label current at that moment.</summary>
    private void ScheduleProgress(long chatId, Run run, TimeSpan wait)
    {
        if (!run.TrySchedule())
        {
            return;
        }

        // The wait starts now, not when the background work gets a thread.
        var delay = Task.Delay(wait, time, run.Cancellation.Token);
        background.Run(async () =>
        {
            try
            {
                await delay;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                run.Unschedule();
            }

            await SendProgressAsync(chatId, run);
        });
    }

    /// <summary>
    /// Sends the run's draft (the caller holds <see cref="Run.Sending"/>). Flood control blocks drafts for Telegram's
    /// <c>retry_after</c>; a timeout or a transient failure only skips this draft; any other refusal means drafts are not
    /// available here, and the run shows typing from then on.
    /// </summary>
    private async Task<DraftOutcome> TrySendDraftAsync(long chatId, Run run, int? thread, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var label = run.Label;
        run.LastDraftAt = now;
        try
        {
            await telegram.SendThinkingDraftAsync(chatId, thread, DraftId(run.PromptId), DraftText(label, now - run.StartedAt), run.CanStop, ct);
            run.ShownLabel = label;
            _health.Reachable();
            return DraftOutcome.Sent;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && TelegramFailures.RetryAfterOf(ex) is { } retryAfter)
        {
            // Counted from the answer, not the request: a slow call never shortens Telegram's wait.
            _health.Reachable();
            _health.Block(retryAfter);
            logger.LogInformation("Telegram rate-limited a draft in chat {ChatId}; next draft in {RetryAfter}.", chatId, retryAfter);
            return DraftOutcome.RateLimited;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (TelegramFailures.IsTimeout(ex, ct) || TelegramFailures.IsTransient(ex, ct)))
        {
            _health.Unreachable(ex);
            logger.LogDebug("A draft in Telegram chat {ChatId} did not get through ({Error}); showing typing this time.", chatId, ex.Message);
            return DraftOutcome.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _health.Reachable();
            logger.LogInformation(ex, "Telegram refused a draft in chat {ChatId}; showing typing instead.", chatId);
            run.UseDraft = false;
            return DraftOutcome.Refused;
        }
    }

    /// <summary>One Warning with the stack trace per run; later failures of the run are a message-only Debug line.</summary>
    private void LogFailure(Run run, Exception ex, long chatId)
    {
        if (run.TryWarn())
        {
            logger.LogWarning(ex, "Refreshing the working indicator of Telegram chat {ChatId} failed; retrying.", chatId);
        }
        else
        {
            logger.LogDebug("Refreshing the working indicator of Telegram chat {ChatId} failed again: {Error}", chatId, ex.Message);
        }
    }

    private static TimeSpan AtLeastMinimum(TimeSpan wait) => wait < MinimumWait ? MinimumWait : wait;

    private static TimeSpan Backoff(int failures)
    {
        var wait = FailureBackoff * Math.Pow(2, Math.Min(failures - 1, 8));
        return wait < DraftRefresh ? wait : DraftRefresh;
    }

    /// <summary>The assistant's topic in topic mode (never created here), else null for the chat itself.</summary>
    private async Task<int?> AssistantThreadAsync(Guid userId, long chatId, CancellationToken ct) =>
        topics is not null && await topics.EnabledAsync(ct)
            ? (await topics.FindAsync(userId, chatId, WorkspaceProjects.AssistantKey, ct))?.ThreadId
            : null;

    private async Task<bool> InFlightAsync(Guid userId, Guid promptId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IIsPromptInFlightHandler>()
            .ExecuteAsync(ct, new IsPromptInFlightRequest(userId, promptId))).InFlight;
    }

    private enum DraftOutcome
    {
        Sent,
        RateLimited,
        Failed,
        Refused,
    }

    private sealed class Run(Guid userId, Guid promptId, DateTimeOffset startedAt, DateTimeOffset until)
    {
        private volatile bool _stopped;
        private volatile bool _canStop;
        private volatile string? _label;
        private long _untilTicks = until.UtcTicks;
        private int _warned;
        private int _scheduled;

        public Guid UserId => userId;
        public Guid PromptId => promptId;

        /// <summary>When the prompt was first started on the chat: the draft's elapsed time counts from here.</summary>
        public DateTimeOffset StartedAt => startedAt;

        /// <summary>The run ends at this time; moved on when the prompt is sent again.</summary>
        public DateTimeOffset Until
        {
            get => new(Interlocked.Read(ref _untilTicks), TimeSpan.Zero);
            set => Interlocked.Exchange(ref _untilTicks, value.UtcTicks);
        }

        /// <summary>The draft offers Telegram's Stop button.</summary>
        public bool CanStop
        {
            get => _canStop;
            set => _canStop = value;
        }

        /// <summary>The progress label the draft shows instead of "Thinking…"; null until the first progress.</summary>
        public string? Label
        {
            get => _label;
            set => _label = value;
        }

        /// <summary>The label of the last draft that went out; changed under <see cref="Sending"/>.</summary>
        public string? ShownLabel { get; set; }

        /// <summary>When the last draft was attempted, for <see cref="ProgressThrottle"/>; changed under <see cref="Sending"/>.</summary>
        public DateTimeOffset LastDraftAt { get; set; } = DateTimeOffset.MinValue;

        /// <summary>The topic drafts go to, boxed once it was looked up; changed under <see cref="Sending"/>.</summary>
        public StrongBox<int?>? Thread { get; set; }

        /// <summary>False once Telegram refused a draft for good (typing from then on); changed under <see cref="Sending"/>.</summary>
        public bool UseDraft { get; set; } = true;
        public SemaphoreSlim Sending { get; } = new(1, 1);
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Stopped => _stopped;

        /// <summary>True the first time only: a run logs one warning, however many refreshes fail.</summary>
        public bool TryWarn() => Interlocked.Exchange(ref _warned, 1) == 0;

        /// <summary>True when no progress send is pending yet (it is now).</summary>
        public bool TrySchedule() => Interlocked.Exchange(ref _scheduled, 1) == 0;

        public void Unschedule() => Interlocked.Exchange(ref _scheduled, 0);

        /// <summary>Ends the run without waiting (it was replaced: the new draft takes its place anyway).</summary>
        public void Cancel()
        {
            _stopped = true;
            Cancellation.Cancel();
        }

        /// <summary>
        /// Ends the run after any send in progress, so nothing of it reaches the chat afterwards; a send that takes
        /// longer than <paramref name="bound"/> is aborted instead of waited for, so the caller (about to deliver a
        /// reply) is never held by a stalled Telegram call. Marked stopped first: no refresh or progress starts a new
        /// send from then on.
        /// </summary>
        public async Task StopAsync(TimeSpan bound, TimeProvider clock)
        {
            _stopped = true;
            using var timeout = new CancellationTokenSource(bound, clock);
            try
            {
                await Sending.WaitAsync(timeout.Token);
                Sending.Release();
            }
            catch (OperationCanceledException)
            {
                // The send in progress is aborted below instead of waited for.
            }

            Cancellation.Cancel();
        }
    }
}
