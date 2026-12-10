namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// The Claude session one machine keeps for a conversation. Claude Code stores a session only as local files on the machine
/// that created it, so the server keeps one id per (conversation, machine): a prompt sent to a machine resumes that machine's
/// own session, and a machine without one starts a fresh session that gets the conversation's context from the server.
/// The conversation itself (its messages, summary and the user's memory) is the server's; this row is only a cache.
/// </summary>
public class ConversationSession
{
    public Guid ConversationId { get; set; }

    /// <summary>The agent's machine name, as the hub knows the connection that answered (never taken from a frame).</summary>
    public string Machine { get; set; } = string.Empty;

    public Guid UserId { get; set; }

    /// <summary>Opaque Claude session id; never logged.</summary>
    public string ClaudeSessionId { get; set; } = string.Empty;

    /// <summary>
    /// The session has had email content in its context. Sent with every prompt that resumes it, so the agent restricts the
    /// run even if its own record was lost. Only grows within a session; a new session id starts from its reply's flag.
    /// </summary>
    public bool Tainted { get; set; }

    /// <summary>
    /// When this session last answered a turn (the time its reply was recorded). Turns answered on other machines after it
    /// are what the session missed: they are sent as a catch-up when it is resumed.
    /// </summary>
    public DateTimeOffset LastTurnAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
