namespace Maiordomus.Application.Features.Conversations.RecordReplyDelivery;

/// <param name="UserId">The reply's owner; a reply of anyone else is never touched.</param>
public sealed record RecordReplyDeliveryRequest(Guid UserId, Guid ReplyId, ReplyDeliveryResult Result);
