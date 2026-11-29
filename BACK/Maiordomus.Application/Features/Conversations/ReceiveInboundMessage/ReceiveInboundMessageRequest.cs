namespace Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;

/// <param name="UserId">The user the channel adapter resolved the chat to; never taken from the message.</param>
/// <param name="ChannelMessageId">Unique within the channel (Telegram: <c>chatId:messageId</c>), for idempotency.</param>
/// <param name="Text">Untrusted chat text: stored and relayed, never logged.</param>
public sealed record ReceiveInboundMessageRequest(
    Guid UserId,
    string Channel,
    string ExternalChatId,
    string ChannelMessageId,
    string Text);
