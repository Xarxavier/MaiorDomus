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

    /// <summary>
    /// Applies the user's Work switch (already stored) to their live agents: each is told to start or stop its
    /// terminal bridges, and while off the relay forgets their tabs, ignores terminal events and refuses
    /// terminal commands with <see cref="BridgeCommandOutcome.WorkDisabled"/>.
    /// </summary>
    Task SetWorkEnabledAsync(Guid userId, bool enabled, CancellationToken ct);

    /// <summary>
    /// The user put the assistant to sleep (already stored): every live agent of the user is told so and
    /// disconnected, agents connecting meanwhile are refused, and every prompt still waiting or in flight is
    /// cancelled for good (never sent or answered again). Returns how many prompts were cancelled.
    /// </summary>
    Task<int> SleepAsync(Guid userId, CancellationToken ct);

    /// <summary>The user woke the assistant (already stored): agents of the user may connect again.</summary>
    Task WakeAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// The user asked to stop the turn of <paramref name="promptId"/>: when it is the user's in-flight prompt and the
    /// agent carrying it announced the <c>cancel</c> capability, that agent is told to cancel it (true). Nothing else
    /// changes here: the agent's <c>msnAgentClaudeCancelled</c> error ends the prompt, else the in-flight timeout does.
    /// </summary>
    Task<bool> CancelPromptAsync(Guid userId, Guid promptId, CancellationToken ct);

    /// <summary>
    /// The run of the user's in-flight prompt as it was sent: which machine carries it and whether it resumed a session that
    /// already had email content. Null when nothing is in flight or the relay does not know (e.g. after a server restart).
    /// </summary>
    InFlightRun? GetInFlightRun(Guid userId) => null;
}

/// <param name="StartedTainted">The prompt resumed a session that had email content (the agent restricts such a run).</param>
public sealed record InFlightRun(Guid PromptId, string Machine, bool StartedTainted);

/// <param name="LastSeenAt">Last frame or connection change of any of the user's agents; null when none connected since the server started.</param>
public sealed record AgentPresence(bool Online, DateTimeOffset? LastSeenAt, string? AgentVersion);
