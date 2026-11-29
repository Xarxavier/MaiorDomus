namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// One chat message of a conversation. Inbound messages are the prompts queued for the agent
/// (<see cref="ConversationMessageStatus.Pending"/> until sent, <see cref="ConversationMessageStatus.Delivered"/>
/// while in flight, then answered or failed); outbound messages are the agent's replies.
/// The text is untrusted chat content: store it, never log it.
/// </summary>
public class ConversationMessage
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public Guid UserId { get; set; }
    public ConversationMessageDirection Direction { get; set; }

    /// <summary>Id the channel gave the message; unique per conversation so a re-delivered update is stored once.</summary>
    public string? ChannelMessageId { get; set; }

    public string Text { get; set; } = string.Empty;
    public ConversationMessageStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the prompt was last sent to the agent; the in-flight timeout counts from here.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    public DateTimeOffset? AnsweredAt { get; set; }
}

public enum ConversationMessageDirection
{
    Inbound,
    Outbound
}

public enum ConversationMessageStatus
{
    Pending,
    Delivered,
    Answered,
    Failed
}
