using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// The live link to each user's local agents (the WebSocket hub in the Host). A user may run one agent
/// per machine. Channel adapters call it after queuing a message, so they never depend on how agents
/// are connected.
/// </summary>
public interface IAgentRelay
{
    /// <summary>All of the user's machines together: online when any is, last seen and version of the most recent.</summary>
    AgentPresence GetPresence(Guid userId);

    /// <summary>
    /// The user's machines seen since the server started, online or not, ordered by name. Only the
    /// user's own machines: callers resolve chat selections against this list, never against ids from chat.
    /// </summary>
    IReadOnlyList<MachinePresence> GetMachines(Guid userId);

    /// <summary>
    /// Tells the relay a prompt was queued for the user. Returns false when no agent of the user is
    /// online; the prompt stays pending and is delivered when one connects.
    /// </summary>
    Task<bool> PromptQueuedAsync(Guid userId, CancellationToken ct);

    /// <summary>Tells the connected agents that the conversation started over (<c>/new</c>).</summary>
    Task ResetAsync(Guid userId, Guid conversationId, CancellationToken ct);

    /// <summary>
    /// Sends a terminal command to the agent of one of the user's machines. Invalid commands are refused
    /// here, before they reach any agent.
    /// </summary>
    Task<BridgeCommandOutcome> SendBridgeCommandAsync(Guid userId, string machine, BridgeCommand command, CancellationToken ct);

    /// <summary>
    /// Sends a command to the agent of one of the user's machines and waits for its answer, at most
    /// <paramref name="timeout"/> (then the result is <c>timeout</c>). Invalid commands are refused before
    /// they reach any agent. Results are not reported as <see cref="IWorkspaceEvents.CommandFailedAsync"/>:
    /// the caller handles them.
    /// </summary>
    Task<BridgeCommandResult> RequestAsync(Guid userId, string machine, BridgeCommand command, TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// Closes every live agent connection that authenticated with this personal access token. Revoking a
    /// token must cut off an agent that is already connected, not only stop new sign-ins with it.
    /// </summary>
    Task DisconnectTokenAsync(Guid tokenId, CancellationToken ct);
}

/// <param name="LastSeenAt">Last frame or connection change of any of the user's agents; null when none connected since the server started.</param>
public sealed record AgentPresence(bool Online, DateTimeOffset? LastSeenAt, string? AgentVersion);
