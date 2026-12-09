using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Application;

/// <summary>Runs one headless Claude Code turn. Cancelling the token must stop the underlying process.</summary>
internal interface IClaudeRunner
{
    Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken ct);
}

/// <summary>Outbound half of the server connection; implementations must allow concurrent senders.</summary>
internal interface IAgentConnection
{
    Task SendAsync(AgentFrame frame, CancellationToken ct);
}

/// <summary>A live server connection. <see cref="ReceiveAsync"/> returns null once the server closes it.</summary>
internal interface IAgentDuplexConnection : IAgentConnection, IAsyncDisposable
{
    Task<ServerFrame?> ReceiveAsync(CancellationToken ct);
}

/// <summary>
/// The terminals on this machine, as the session sees them: told which server connection is current,
/// and asked to run the server's terminal commands. Every command gets exactly one result frame.
/// </summary>
internal interface IBridgeCommands
{
    /// <summary>Makes this the connection terminal events and tab lists go to, and sends the current tabs.</summary>
    Task AttachAsync(IAgentConnection server, CancellationToken ct);

    void Detach(IAgentConnection server);

    Task HandleAsync(BridgeCommandFrame command, IAgentConnection server, CancellationToken ct);
}

/// <summary>
/// The terminal bridges as a whole, switched by the user's Work setting (<c>work_enabled</c> / <c>work_disabled</c>).
/// Off means nothing bridge-related runs: no terminal connection, no directory watch, no rescan.
/// </summary>
internal interface IWorkSwitch
{
    Task SetEnabledAsync(bool enabled, CancellationToken ct);
}

/// <summary>Clones git repositories into this machine's projects folder. Every command gets exactly one result frame.</summary>
internal interface IWorkspaceCommands
{
    Task HandleAsync(WorkspaceCommandFrame command, IAgentConnection server, CancellationToken ct);
}

/// <param name="SessionTainted">The server says the session to resume has had email content (restricted run).</param>
/// <param name="Observer">Told by the runner whether the run ended tainted, even when it ends with an exception.</param>
internal sealed record ClaudeRunRequest(string Prompt, string? ResumeSessionId, bool SessionTainted = false, ClaudeRunObserver? Observer = null);

/// <summary>What the runner reports about a run beside its result, so a caller learns it even from a timeout or a crash.</summary>
/// <param name="toolUse">
/// Told the name of each tool Claude starts using, while the run goes on (from the runner's output reader thread; it must not
/// block). The name is untrusted: the caller validates it before relaying it.
/// </param>
internal sealed class ClaudeRunObserver(Action<string>? toolUse = null)
{
    private volatile bool _tainted;

    /// <summary>The run had email content in its context (set before the run's result or exception reaches the caller).</summary>
    public bool Tainted => _tainted;

    public void ReportTainted() => _tainted = true;

    public void ReportToolUse(string name) => toolUse?.Invoke(name);
}

internal enum ClaudeRunStatus
{
    Succeeded,
    Failed,

    /// <summary>Claude printed more than the agent accepts; the run was killed and no text is relayed.</summary>
    OutputTooLarge,

    /// <summary>
    /// The session to resume does not exist on this machine (its files were deleted): Claude said
    /// <c>No conversation found with session ID</c>. Only reported for a run that resumed a session.
    /// </summary>
    SessionNotFound,
}

/// <summary>
/// Outcome of a Claude run. <see cref="Detail"/> is for the local log only and is never sent to the
/// server, so raw CLI output cannot leak through the relay.
/// </summary>
internal sealed record ClaudeRunResult(ClaudeRunStatus Status, string? Text, string? SessionId, string? Detail)
{
    /// <summary>The run had email content in its context: reported to the server, which keeps the session restricted.</summary>
    public bool Tainted { get; init; }

    public static ClaudeRunResult Success(string text, string sessionId) => new(ClaudeRunStatus.Succeeded, text, sessionId, null);

    public static ClaudeRunResult Failure(string detail) => new(ClaudeRunStatus.Failed, null, null, detail);

    public static ClaudeRunResult OutputTooLarge(string detail) => new(ClaudeRunStatus.OutputTooLarge, null, null, detail);

    public static ClaudeRunResult SessionNotFound(string detail) => new(ClaudeRunStatus.SessionNotFound, null, null, detail);
}
