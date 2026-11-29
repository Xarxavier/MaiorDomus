namespace Maiordomus.Application.Common.Entities;

/// <summary>A Telegram chat bound to a user, keyed by the user. Both sides are unique: a chat speaks for exactly one user, and a user has one chat.</summary>
public class TelegramLink
{
    public Guid UserId { get; set; }
    public long ChatId { get; set; }
    public DateTimeOffset LinkedAt { get; set; }

    /// <summary>The bot message in this chat that shows the live dashboard, edited in place; null until <c>/panel</c>.</summary>
    public int? DashboardMessageId { get; set; }
}
