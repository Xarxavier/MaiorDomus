namespace Maiordomus.Host.Agents;

/// <summary>
/// One live agent connection as the hub sees it. The WebSocket adapter implements it; tests use a
/// fake, so the relay logic runs without sockets.
/// </summary>
public interface IAgentSocket
{
    /// <summary>Sends one JSON text frame. Implementations serialize concurrent sends.</summary>
    Task SendAsync(string json, CancellationToken ct);

    /// <summary>Closes the connection, telling the agent why.</summary>
    Task CloseAsync(AgentCloseStatus status, string reason, CancellationToken ct);
}

/// <summary>
/// Why the server closes an agent connection: <see cref="Normal"/> for an expected end (its token was
/// revoked), <see cref="PolicyViolation"/> when the connection is no longer allowed to serve (replaced).
/// </summary>
public enum AgentCloseStatus
{
    Normal,
    PolicyViolation,
}
