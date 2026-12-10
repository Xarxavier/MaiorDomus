using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Receives what an agent reports about a terminal update (<c>bridge_terminal_update</c>). Only news of an update the user
/// confirmed on that machine and terminal instance, not yet finished nor expired, reaches the user's chat, at most one final
/// notice per update; anything else is dropped.
/// </summary>
public interface ITerminalUpdateNotices
{
    Task TerminalUpdatedAsync(Guid userId, BridgeTerminalUpdated update, CancellationToken ct);
}
