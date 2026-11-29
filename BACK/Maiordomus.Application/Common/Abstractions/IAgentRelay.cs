namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// The live link to each user's local agent (the WebSocket hub in the Host). Channel adapters call it
/// after queuing a message, so they never depend on how the agent is connected.
/// </summary>
public interface IAgentRelay
{
    AgentPresence GetPresence(Guid userId);

    /// <summary>
    /// Tells the relay a prompt was queued for the user. Returns false when the user's agent is offline;
    /// the prompt stays pending and is delivered when the agent connects.
    /// </summary>
    Task<bool> PromptQueuedAsync(Guid userId, CancellationToken ct);

    /// <summary>Tells a connected agent that the conversation started over (<c>/new</c>).</summary>
    Task ResetAsync(Guid userId, Guid conversationId, CancellationToken ct);

    /// <summary>
    /// Closes every live agent connection that authenticated with this personal access token. Revoking a
    /// token must cut off an agent that is already connected, not only stop new sign-ins with it.
    /// </summary>
    Task DisconnectTokenAsync(Guid tokenId, CancellationToken ct);
}

/// <param name="LastSeenAt">Last frame or connection change of the agent; null when it never connected since the server started.</param>
public sealed record AgentPresence(bool Online, DateTimeOffset? LastSeenAt, string? AgentVersion);
