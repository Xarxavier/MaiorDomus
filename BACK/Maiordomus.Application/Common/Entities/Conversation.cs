namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// The single active conversation a user has on one channel. The Claude sessions that serve it are kept per machine
/// (<see cref="ConversationSession"/>); <see cref="ExternalChatId"/> follows the chat the user last wrote from, so replies
/// reach it.
/// </summary>
public class Conversation
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string ExternalChatId { get; set; } = string.Empty;

    /// <summary>
    /// Legacy: the one session id of servers before per-machine sessions. No longer written; a conversation without
    /// <see cref="ConversationSession"/> rows hands it (and <see cref="SessionTainted"/>) to the first machine that gets a
    /// prompt, then both are cleared.
    /// </summary>
    public string? ClaudeSessionId { get; set; }

    /// <summary>Legacy taint of <see cref="ClaudeSessionId"/>; see there.</summary>
    public bool SessionTainted { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// When the conversation was last started over (<c>/new</c>). A reply to a prompt sent before this instant must not
    /// bring an old session back, and the context of a fresh session only shows turns after it.
    /// </summary>
    public DateTimeOffset? ResetAt { get; set; }
}
