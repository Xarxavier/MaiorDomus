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
    Task CloseAsync(string reason, CancellationToken ct);
}
