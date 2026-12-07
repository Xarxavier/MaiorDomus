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
/// <see cref="MaxDuration"/>. A courtesy: failures are logged and never reach the caller. A singleton.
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

    /// <summary>Starts the indicator of <paramref name="promptId"/> on the chat; returns at once. A no-op when it already runs.</summary>
    public void Start(Guid userId, long chatId, Guid promptId)
    {
        var run = new Run(promptId);
        Run? previous;
        lock (_gate)
        {
            if (_runs.TryGetValue(chatId, out previous) && previous.PromptId == promptId)
            {
                return;
            }

            _runs[chatId] = run;
        }

        previous?.Cancel();
        background.Run(() => LoopAsync(userId, chatId, run));
    }

    /// <summary>
    /// Ends the chat's indicator (only when it shows <paramref name="promptId"/>, if given). Once this returns no
    /// draft or typing of it is being sent or will be.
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

        await run.StopAsync();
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
        var draftId = DraftId(run.PromptId);
        var useDraft = true;
        try
        {
            var thread = await AssistantThreadAsync(userId, chatId, ct);
            while (time.GetUtcNow() < until)
            {
                // Sending happens under the run's lock, so StopAsync can wait for a send in progress to finish.
                await run.Sending.WaitAsync(ct);
                try
                {
                    if (run.Stopped || !await InFlightAsync(userId, run.PromptId, ct))
                    {
                        return;
                    }

                    useDraft = await ShowAsync(chatId, thread, draftId, useDraft, ct);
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

    /// <summary>Shows the draft, or "typing…" when drafts are refused; returns whether drafts are still in use.</summary>
    private async Task<bool> ShowAsync(long chatId, int? thread, int draftId, bool useDraft, CancellationToken ct)
    {
        if (useDraft)
        {
            try
            {
                await telegram.SendThinkingDraftAsync(chatId, thread, draftId, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogInformation(ex, "Telegram refused a draft in chat {ChatId}; showing typing instead.", chatId);
            }
        }

        await telegram.SendTypingAsync(chatId, thread, ct);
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

    private sealed class Run(Guid promptId)
    {
        private volatile bool _stopped;

        public Guid PromptId => promptId;
        public SemaphoreSlim Sending { get; } = new(1, 1);
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Stopped => _stopped;

        /// <summary>Ends the run without waiting (it was replaced: the new draft takes its place anyway).</summary>
        public void Cancel()
        {
            _stopped = true;
            Cancellation.Cancel();
        }

        /// <summary>Ends the run after any send in progress, so nothing of it reaches the chat afterwards.</summary>
        public async Task StopAsync()
        {
            _stopped = true;
            await Sending.WaitAsync();
            Sending.Release();
            Cancellation.Cancel();
        }
    }
}
