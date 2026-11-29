namespace Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;

/// <param name="Duplicate">True when the channel message was already stored; the caller must not relay it again.</param>
public sealed record ReceiveInboundMessageResponse(Guid MessageId, Guid ConversationId, bool Duplicate);
