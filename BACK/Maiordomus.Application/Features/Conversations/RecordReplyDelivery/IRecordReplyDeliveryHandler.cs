namespace Maiordomus.Application.Features.Conversations.RecordReplyDelivery;

public interface IRecordReplyDeliveryHandler
{
    /// <summary>
    /// Records how handing an undelivered reply (outbound <c>pending</c>) to its chat went:
    /// <see cref="ReplyDeliveryResult.NotSent"/> keeps it for <c>GetUndeliveredReplies</c>;
    /// <see cref="ReplyDeliveryResult.Delivered"/> marks it delivered; <see cref="ReplyDeliveryResult.Failed"/> gives it up.
    /// </summary>
    Task<RecordReplyDeliveryResponse> ExecuteAsync(CancellationToken ct, RecordReplyDeliveryRequest request);
}
