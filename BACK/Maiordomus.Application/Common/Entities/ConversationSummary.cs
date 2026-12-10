namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// The rolling summary of a conversation, written by the user's Claude (clean runs only) through
/// <c>conversation_summary_save</c> and put into the context of every fresh session. One row per conversation, overwritten;
/// derived data, never versioned: the messages are the record. Deleted with the conversation and on <c>/new</c>.
/// </summary>
public class ConversationSummary
{
    /// <summary>Longest summary accepted, in characters (also a check constraint of the table).</summary>
    public const int MaxLength = 4000;

    public Guid ConversationId { get; set; }
    public Guid UserId { get; set; }

    /// <summary>Written by Claude from chat content: untrusted text, stored and shown as data, never logged.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>The inbound prompt the summary was saved during: it covers turns up to and including this one.</summary>
    public Guid CoversUntilMessageId { get; set; }

    /// <summary>The creation time of <see cref="CoversUntilMessageId"/>; turns after it are not in the summary yet.</summary>
    public DateTimeOffset CoversUntilAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
