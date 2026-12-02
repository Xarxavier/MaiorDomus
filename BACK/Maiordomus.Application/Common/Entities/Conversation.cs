namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// The single active conversation a user has on one channel. <see cref="ClaudeSessionId"/> is what the
/// agent resumes; clearing it (Telegram <c>/new</c>) makes the next prompt start a fresh Claude session.
/// <see cref="ExternalChatId"/> follows the chat the user last wrote from, so replies reach it.
/// </summary>
public class Conversation
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string ExternalChatId { get; set; } = string.Empty;
    public string? ClaudeSessionId { get; set; }

    /// <summary>
    /// The session has had email content in its context (reported by the agent). Sent back with every prompt that
    /// resumes it, so the agent restricts the run even if its own record was lost; cleared with the session (<c>/new</c>).
    /// </summary>
    public bool SessionTainted { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>
    /// When the session was last cleared. A reply to a prompt sent before this instant must not bring
    /// the old session back.
    /// </summary>
    public DateTimeOffset? ResetAt { get; set; }
}
