using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Application;

/// <summary>
/// Turns one <see cref="PromptFrame"/> into exactly one <see cref="ReplyFrame"/> or <see cref="ErrorFrame"/>.
/// The timeout is owned here (not by the runner) so it is enforced the same way for every adapter
/// and can be tested with a fake clock.
/// </summary>
internal sealed class PromptProcessor(IClaudeRunner runner, TimeProvider time, TimeSpan timeout, Action<string>? log = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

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
    public async Task ProcessAsync(PromptFrame prompt, IAgentConnection connection, CancellationToken ct)
    {
        string? sessionId;
        lock (_gate)
        {
            sessionId = _resetConversations.Remove(prompt.ConversationId) ? null : prompt.SessionId;
        }

        using var timeoutCts = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        AgentFrame response;
        try
        {
            var result = await runner.RunAsync(new ClaudeRunRequest(prompt.Text, sessionId), linked.Token);
            if (result is { Status: ClaudeRunStatus.Succeeded, Text: not null, SessionId: not null })
            {
                response = new ReplyFrame(prompt.Id, result.Text, result.SessionId);
            }
            else if (result.Status == ClaudeRunStatus.OutputTooLarge)
            {
                log?.Invoke($"Claude output too large for prompt {prompt.Id}: {result.Detail}");
                response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeOutputTooLarge);
            }
            else
            {
                log?.Invoke($"Claude failed for prompt {prompt.Id}: {result.Detail}");
                response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeFailed);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            log?.Invoke($"Claude timed out after {timeout} for prompt {prompt.Id}.");
            response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeTimeout);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Claude failed for prompt {prompt.Id}: {ex.Message}");
            response = new ErrorFrame(prompt.Id, ErrorFrame.ClaudeFailed);
        }

        await connection.SendAsync(response, ct);
    }
}
