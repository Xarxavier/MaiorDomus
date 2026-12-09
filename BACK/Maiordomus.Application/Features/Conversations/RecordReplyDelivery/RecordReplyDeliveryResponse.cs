namespace Maiordomus.Application.Features.Conversations.RecordReplyDelivery;

/// <param name="Changed">False when the reply is unknown, not the user's, or not in a state this result applies to.</param>
public sealed record RecordReplyDeliveryResponse(bool Changed);
