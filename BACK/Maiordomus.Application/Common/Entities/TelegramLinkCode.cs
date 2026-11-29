namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// A short-lived, single-use code that proves a Telegram chat belongs to the signed-in user who
/// requested it. Only its hash is stored, so a database leak does not let anybody link a chat.
/// </summary>
public class TelegramLinkCode
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}
