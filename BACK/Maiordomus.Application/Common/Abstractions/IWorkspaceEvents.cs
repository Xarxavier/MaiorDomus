using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// What the agent relay reports about a user's machines and terminal tabs, for the chat channels to
/// show (the Telegram dashboard and notices). The relay resolves implementations when an event happens,
/// not when it is built, so an implementation may itself depend on <see cref="IAgentRelay"/>.
/// Implementations must return quickly: the relay awaits them on the agent's receive loop.
/// </summary>
public interface IWorkspaceEvents
{
    /// <summary>A machine connected, disconnected or reported a new tab list.</summary>
    Task MachinesChangedAsync(Guid userId, CancellationToken ct);

    Task TurnFinishedAsync(Guid userId, BridgeTurnFinished turn, CancellationToken ct);

    Task NeedsYouAsync(Guid userId, BridgeNeedsYou request, CancellationToken ct);

    Task CommandFailedAsync(Guid userId, BridgeCommandFailed failure, CancellationToken ct);

    /// <summary>A terminal typed text but skipped its Enter because a prompt opened (<c>send_dropped</c>).</summary>
    Task SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct);
}
