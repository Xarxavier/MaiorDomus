using System.Runtime.CompilerServices;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.IsPromptInFlight;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Shows the user that the assistant is working on a prompt: Telegram's "Thinking…" draft (<c>sendMessageDraft</c>
/// with empty text) in the assistant's topic, or the chat itself, refreshed every <see cref="DraftRefresh"/> while
/// the prompt is in flight. Where drafts are refused it shows "typing…" instead, refreshed every
/// <see cref="TypingRefresh"/>. One indicator per chat: a new prompt replaces the previous one. It ends when the
/// prompt is no longer in flight (checked before every refresh), on <see cref="StopAsync"/>, or after
/// <see cref="MaxDuration"/>. The draft may offer Telegram's Stop button (the agent can cancel the prompt) and show a
/// progress label instead of "Thinking…" (<see cref="ShowProgressAsync"/>); "typing…" shows neither. A courtesy:
/// failures are logged and never reach the caller. A singleton.
/// </summary>
public sealed class TelegramWorkingIndicator(
    ITelegramApi telegram,
    IServiceScopeFactory scopes,
    TimeProvider time,
    TelegramBackgroundWork background,
    ILogger<TelegramWorkingIndicator> logger,
    TelegramTopics? topics = null)
{
    /// <summary>A draft lives about 30 s; it is sent again well before.</summary>
    public static readonly TimeSpan DraftRefresh = TimeSpan.FromSeconds(20);

    /// <summary>"typing…" lasts about 5 s.</summary>
    public static readonly TimeSpan TypingRefresh = TimeSpan.FromSeconds(4);

    /// <summary>Never longer than a prompt may stay in flight.</summary>
    public static TimeSpan MaxDuration => GetNextPendingPromptHandler.InFlightTimeout;

    private readonly Lock _gate = new();
    private readonly Dictionary<long, Run> _runs = [];

    /// <summary>
    /// Starts the indicator of <paramref name="promptId"/> on the chat; returns at once. When it already runs only
    /// <paramref name="canStop"/> true is applied: the Stop button shows from the next refresh on.
    /// </summary>
    public void Start(Guid userId, long chatId, Guid promptId, bool canStop = false)
    {
        var run = new Run(userId, promptId) { CanStop = canStop };
        Run? previous;
        lock (_gate)
        {
            if (_runs.TryGetValue(chatId, out previous) && previous.PromptId == promptId)
            {
                if (canStop)
                {
                    previous.CanStop = true;
                }

                return;
            }

            _runs[chatId] = run;
        }

        previous?.Cancel();
        background.Run(() => LoopAsync(userId, chatId, run));
    }

    /// <summary>
    /// How long <see cref="StopAsync"/> waits for a draft or typing call in progress before aborting it (real time:
    /// it bounds a stalled HTTP call, not the indicator's schedule).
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

        await run.StopAsync(StopWait);
    }

    /// <summary>
    /// Shows <paramref name="label"/> on the chat's indicator of <paramref name="promptId"/>: sent at once when the draft
    /// is already showing, and on every later refresh. Nothing when the indicator shows another prompt, is stopped or
    /// fell back to typing. Never sends after <see cref="StopAsync"/> of that prompt returned; never throws.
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
        var ct = run.Cancellation.Token;
        try
        {
            await run.Sending.WaitAsync(ct);
            try
            {
                // Before the loop's first draft there is nothing to update: that draft already carries the label.
                if (run.Stopped || run.Thread is not { } thread || !run.UseDraft || !await InFlightAsync(run.UserId, promptId, ct))
                {
                    return;
                }

                run.UseDraft = await ShowAsync(chatId, run, thread.Value, typingFallback: false, ct);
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

    private async Task LoopAsync(Guid userId, long chatId, Run run)
    {
        var ct = run.Cancellation.Token;
        var until = time.GetUtcNow() + MaxDuration;
        try
        {
            var thread = await AssistantThreadAsync(userId, chatId, ct);
            while (time.GetUtcNow() < until)
            {
                // Sending happens under the run's lock, so StopAsync can wait for a send in progress to finish.
                await run.Sending.WaitAsync(ct);
                bool useDraft;
                try
                {
                    if (run.Stopped || !await InFlightAsync(userId, run.PromptId, ct))
                    {
                        return;
                    }

                    run.Thread = new StrongBox<int?>(thread);
                    run.UseDraft = useDraft = await ShowAsync(chatId, run, thread, typingFallback: true, ct);
                }
                finally
                {
                    run.Sending.Release();
                }

                await Task.Delay(useDraft ? DraftRefresh : TypingRefresh, time, ct);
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

    /// <summary>
    /// Shows the run's draft (its label, else "Thinking…", with Stop when it can), or "typing…" once drafts are refused
    /// (only with <paramref name="typingFallback"/>); returns whether drafts are still in use. The caller holds
    /// <see cref="Run.Sending"/>.
    /// </summary>
    private async Task<bool> ShowAsync(long chatId, Run run, int? thread, bool typingFallback, CancellationToken ct)
    {
        if (run.UseDraft)
        {
            try
            {
                await telegram.SendThinkingDraftAsync(chatId, thread, DraftId(run.PromptId), run.Label ?? string.Empty, run.CanStop, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "Telegram refused a draft in chat {ChatId}; showing typing instead.", chatId);
            }
        }

        // Stopped while the draft was failing: nothing more may reach the chat.
        if (typingFallback && !run.Stopped)
        {
            await telegram.SendTypingAsync(chatId, thread, ct);
        }

        return false;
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

    private sealed class Run(Guid userId, Guid promptId)
    {
        private volatile bool _stopped;
        private volatile bool _canStop;
        private volatile string? _label;

        public Guid UserId => userId;
        public Guid PromptId => promptId;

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

        /// <summary>The topic drafts go to, boxed once the first draft or typing was sent; changed under <see cref="Sending"/>.</summary>
        public StrongBox<int?>? Thread { get; set; }

        /// <summary>False once Telegram refused a draft (typing from then on); changed under <see cref="Sending"/>.</summary>
        public bool UseDraft { get; set; } = true;
        public SemaphoreSlim Sending { get; } = new(1, 1);
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Stopped => _stopped;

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
        public async Task StopAsync(TimeSpan bound)
        {
            _stopped = true;
            if (await Sending.WaitAsync(bound))
            {
                Sending.Release();
            }

            Cancellation.Cancel();
        }
    }
}
