namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Pushes a message to the user's linked chat channel (Telegram today). Used by features that
/// speak first, such as due reminders. Implemented by the channel adapter; when the user has no
/// linked channel it returns false instead of throwing.
/// </summary>
public interface IUserNotifier
{
    Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct);
}
