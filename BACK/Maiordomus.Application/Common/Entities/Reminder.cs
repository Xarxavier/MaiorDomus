namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// Something the server must tell the user at <see cref="DueAt"/>. The server pushes it by itself, so
/// delivery state lives here: <see cref="NotifiedAt"/> is set only after the channel accepted the
/// message, and <see cref="LastAttemptAt"/> spaces retries while the user has no reachable channel.
/// </summary>
public class Reminder
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Text { get; set; } = string.Empty;

    /// <summary>Stored in UTC; callers may send any offset.</summary>
    public DateTimeOffset DueAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? NotifiedAt { get; set; }
    public DateTimeOffset? LastAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
