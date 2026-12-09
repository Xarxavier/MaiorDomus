namespace Maiordomus.Application.Features.Conversations.RecordReplyDelivery;

/// <summary>How handing a reply to its chat went.</summary>
public enum ReplyDeliveryResult
{
    /// <summary>The chat has it.</summary>
    Delivered,

    /// <summary>It provably did not reach the chat app: kept as undelivered and handed out again later.</summary>
    NotSent,

    /// <summary>Refused, or it may have arrived: never handed out again, so the user never gets it twice.</summary>
    Failed,
}
