using Maiordomus.Agent.Protocol;
using Maiordomus.Shared;

namespace Maiordomus.Agent.Application;

/// <summary>
/// Turns one <see cref="PromptFrame"/> into exactly one <see cref="ReplyFrame"/> or <see cref="ErrorFrame"/>.
/// The timeout is owned here (not by the runner) so it is enforced the same way for every adapter
/// and can be tested with a fake clock. A run that starts a new Claude session gets the server's record of the conversation
/// (<see cref="PromptFrame.Context"/>) in front of the user's text, and a resumed one the turns other machines answered
/// meanwhile (<see cref="PromptFrame.CatchUp"/>); both are untrusted data and never logged.
/// </summary>
internal sealed class PromptProcessor(IClaudeRunner runner, TimeProvider time, TimeSpan timeout, Action<string>? log = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Protocol limit of <see cref="PromptFrame.Context"/> (the server sends at most 16 000); a longer one is ignored.</summary>
    public const int MaxContextLength = 24_000;

    /// <summary>Protocol limit of <see cref="PromptFrame.CatchUp"/> (the server sends at most 12 000); a longer one is ignored.</summary>
    public const int MaxCatchUpLength = 16_000;

    // Conversations reset since their last prompt. A prompt can already be queued on the server with
    // the old session id when the user asks for a fresh start, so the next prompt ignores it.
    private readonly HashSet<string> _resetConversations = [];
    private readonly Lock _gate = new();

    public void Reset(ResetFrame frame)
    {
        lock (_gate)
        {
            _resetConversations.Add(frame.ConversationId);
        }
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> only when <paramref name="ct"/> (shutdown) is cancelled.</summary>
    /// <param name="cancel">
    /// The user stopped this turn (<see cref="CancelFrame"/>): the run is stopped and answered with
    /// <see cref="ErrorFrame.ClaudeCancelled"/>. A run that already finished is answered as usual.
    /// </param>
    /// <remarks>
    /// While Claude runs, each tool it starts is relayed as a <see cref="ProgressFrame"/> (valid names only), always before the
    /// turn's reply or error and never after it.
    /// </remarks>
    /// <param name="handingBack">
    /// Called just before the prompt is handed back to the server (<see cref="ErrorFrame.ClaudeSessionNotFound"/>), so the caller
    /// forgets it in time for the server's resend, which may arrive at once.
    /// </param>
    /// <returns>True when the prompt was handed back to the server instead of answered.</returns>
    public async Task<bool> ProcessAsync(
        PromptFrame prompt, IAgentConnection connection, CancellationToken ct, CancellationToken cancel = default, Action? handingBack = null)
    {
        var requeue = false;
        string? sessionId;
        lock (_gate)
        {
            sessionId = _resetConversations.Remove(prompt.ConversationId) ? null : prompt.SessionId;
        }

        // A fresh session (reset, or none yet) has no mail in it, whatever the server said about the old one.
        var sessionTainted = sessionId is not null && prompt.SessionTainted;
        var context = WithinLimit(prompt.Context, MaxContextLength, "context", prompt.Id);
        var catchUp = WithinLimit(prompt.CatchUp, MaxCatchUpLength, "catch-up", prompt.Id);
        // A new session learns the conversation from the server's context, a resumed one only what it missed. A run that
        // starts tainted could not save the summary anyway (it is a write tool), so it is not asked to.
        var text = PromptPreamble.Compose(sessionId is null ? context : catchUp, prompt.Text, prompt.SummaryDue && !sessionTainted);
        var progress = new ProgressRelay(prompt.Id, connection, ct, log);
        var observer = new ClaudeRunObserver(progress.Report);
        // Taint of a resumed session that turned out to be missing: kept on an error of the retry, never on its reply.
        var missingSessionTainted = false;

        // One timeout and one stop for the whole turn, the retry of a missing session included.
        using var timeoutCts = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token, cancel);

        AgentFrame response;
        try
        {
            var result = await runner.RunAsync(new ClaudeRunRequest(text, sessionId, sessionTainted, observer), linked.Token);
            if (result.Status == ClaudeRunStatus.SessionNotFound && sessionId is not null && cancel.IsCancellationRequested)
            {
                // The user stopped this turn while the session turned out to be missing: it is neither handed back nor retried,
                // but answered as stopped (below), keeping the missing session's taint.
                missingSessionTainted = sessionTainted || result.Tainted;
                cancel.ThrowIfCancellationRequested();
            }

            // Nothing to start a new session with: the server forgets this machine's session and sends the prompt again as a new
            // session with the conversation's context.
            requeue = result.Status == ClaudeRunStatus.SessionNotFound && sessionId is not null && context is null && prompt.RequeueOnMissingSession;
            if (requeue)
            {
                log?.Invoke($"Session {sessionId} not found on this machine; asking the server to send prompt {prompt.Id} again.");
            }
            else if (result.Status == ClaudeRunStatus.SessionNotFound && sessionId is not null)
            {
                // The session's files are gone from this machine: the server would send its id again with every message,
                // so this prompt runs once more as a new session, whose id the reply carries. A new session has no mail in it,
                // and it learns the conversation from the server's context (a catch-up only fits the lost session).
                log?.Invoke($"Session {sessionId} not found on this machine; starting a new one for prompt {prompt.Id}.");
                missingSessionTainted = sessionTainted || result.Tainted;
                sessionTainted = false;
                observer = new ClaudeRunObserver(progress.Report);
                result = await runner.RunAsync(new ClaudeRunRequest(PromptPreamble.Compose(context, prompt.Text, prompt.SummaryDue), null, false, observer), linked.Token);
            }

            if (requeue)
            {
                response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeSessionNotFound, sessionTainted || result.Tainted);
            }
            else if (result is { Status: ClaudeRunStatus.Succeeded, Text: not null, SessionId: not null })
            {
                response = new ReplyFrame(prompt.Id, result.Text, result.SessionId, result.Tainted);
            }
            else if (result.Status == ClaudeRunStatus.OutputTooLarge)
            {
                log?.Invoke($"Claude output too large for prompt {prompt.Id}: {result.Detail}");
                response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeOutputTooLarge, result.Tainted || missingSessionTainted);
            }
            else
            {
                log?.Invoke($"Claude failed for prompt {prompt.Id}: {result.Detail}");
                response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeFailed, result.Tainted || missingSessionTainted);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            log?.Invoke($"Claude was stopped by the user for prompt {prompt.Id}.");
            // Like a timeout: the runner reported the run's taint to the observer before the exception left it.
            response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeCancelled, sessionTainted || observer.Tainted || missingSessionTainted);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            log?.Invoke($"Claude timed out after {timeout} for prompt {prompt.Id}.");
            // The runner reported the run's taint to the observer before the exception left it.
            response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeTimeout, sessionTainted || observer.Tainted || missingSessionTainted);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Claude failed for prompt {prompt.Id}: {ex.Message}");
            response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeFailed, sessionTainted || observer.Tainted || missingSessionTainted);
        }

        finally
        {
            // Progress of this turn ends here, so none can follow its reply or error.
            await progress.CloseAsync();
        }

        if (requeue)
        {
            handingBack?.Invoke();
        }

        await connection.SendAsync(response, ct);
        return requeue;
    }

    /// <summary>A server field over its protocol limit is ignored (the run goes on without it); only its length is logged.</summary>
    private string? WithinLimit(string? field, int limit, string name, string promptId)
    {
        if (field is null || field.Length <= limit)
        {
            return field;
        }

        log?.Invoke($"Ignored the {name} of prompt {promptId}: {field.Length} characters, over the limit of {limit}.");
        return null;
    }

    /// <summary>
    /// Sends one turn's progress frames in the order Claude used the tools, off the runner's reader thread. A frame that
    /// cannot be sent is only logged: progress is a hint, and a broken socket fails the turn's own answer anyway.
    /// </summary>
    private sealed class ProgressRelay(string promptId, IAgentConnection connection, CancellationToken ct, Action<string>? log)
    {
        private readonly Lock _gate = new();
        private Task _tail = Task.CompletedTask;
        private bool _closed;

        public void Report(string tool)
        {
            if (!ProgressFrame.IsRelayableTool(tool))
            {
                return;
            }

            lock (_gate)
            {
                if (_closed)
                {
                    return;
                }

                _tail = _tail.ContinueWith(_ => SendAsync(new ProgressFrame(promptId, tool)), CancellationToken.None,
                    TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            }
        }

        public Task CloseAsync()
        {
            lock (_gate)
            {
                _closed = true;
                return _tail;
            }
        }

        private async Task SendAsync(ProgressFrame frame)
        {
            try
            {
                await connection.SendAsync(frame, ct);
            }
            catch (Exception ex)
            {
                log?.Invoke($"Progress for prompt {frame.Id} could not be sent: {ex.Message}");
            }
        }
    }
}
