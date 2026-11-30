namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// A forum topic the bot created in the user's private chat: the assistant's topic, or one per project
/// (<see cref="Key"/>, see <c>WorkspaceProjects</c>). Kept with the chat it lives in, so a topic of a chat the
/// user unlinked is never used again (relinking deletes the link row and, with it, its topics).
/// </summary>
public class TelegramTopic
{
    public Guid UserId { get; set; }
    public string Key { get; set; } = string.Empty;
    public long ChatId { get; set; }
    public int ThreadId { get; set; }
    public string Title { get; set; } = string.Empty;

    /// <summary>The PC the user last chose for this project: text typed in the topic goes there.</summary>
    public string? Machine { get; set; }

    /// <summary>The tab last used on <see cref="Machine"/> for this project.</summary>
    public string? TabId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
