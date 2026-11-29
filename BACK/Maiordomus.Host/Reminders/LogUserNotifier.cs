using Maiordomus.Application.Common.Abstractions;

namespace Maiordomus.Host.Reminders;

/// <summary>
/// Used only when no chat channel adapter is registered. It answers false, so due reminders stay
/// pending and are pushed once a real channel exists, instead of being marked delivered unseen.
/// </summary>
public sealed class LogUserNotifier(ILogger<LogUserNotifier> logger) : IUserNotifier
{
    public Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct)
    {
        // The text is the user's private content: only the id is logged.
        logger.LogWarning("No chat channel is configured; a message for user {UserId} was not delivered.", userId);
        return Task.FromResult(false);
    }
}
