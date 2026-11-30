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

internal sealed record ClaudeRunRequest(string Prompt, string? ResumeSessionId);

internal enum ClaudeRunStatus
{
    Succeeded,
    Failed,

    /// <summary>Claude printed more than the agent accepts; the run was killed and no text is relayed.</summary>
    OutputTooLarge,
}

/// <summary>
/// Outcome of a Claude run. <see cref="Detail"/> is for the local log only and is never sent to the
/// server, so raw CLI output cannot leak through the relay.
/// </summary>
internal sealed record ClaudeRunResult(ClaudeRunStatus Status, string? Text, string? SessionId, string? Detail)
{
    public static ClaudeRunResult Success(string text, string sessionId) => new(ClaudeRunStatus.Succeeded, text, sessionId, null);

    public static ClaudeRunResult Failure(string detail) => new(ClaudeRunStatus.Failed, null, null, detail);

    public static ClaudeRunResult OutputTooLarge(string detail) => new(ClaudeRunStatus.OutputTooLarge, null, null, detail);
}
