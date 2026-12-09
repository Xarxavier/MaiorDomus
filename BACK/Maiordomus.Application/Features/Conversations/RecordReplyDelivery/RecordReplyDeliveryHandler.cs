using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.RecordReplyDelivery;

public sealed class RecordReplyDeliveryHandler(IMaiordomusDb db, TimeProvider time) : IRecordReplyDeliveryHandler
{
    public async Task<RecordReplyDeliveryResponse> ExecuteAsync(CancellationToken ct, RecordReplyDeliveryRequest request)
    {
        var reply = await db.Set<ConversationMessage>()
            .AsTracking()
            .SingleOrDefaultAsync(m => m.Id == request.ReplyId
                && m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Outbound, ct);
        if (reply is null)
        {
            return new RecordReplyDeliveryResponse(false);
        }

        switch (request.Result)
        {
            // It did not get through: it stays undelivered for the next attempt.
            case ReplyDeliveryResult.NotSent when reply.Status == ConversationMessageStatus.Pending:
                reply.Status = ConversationMessageStatus.Pending;
                reply.DeliveredAt = null;
                break;
            case ReplyDeliveryResult.Delivered when reply.Status == ConversationMessageStatus.Pending:
                reply.Status = ConversationMessageStatus.Delivered;
                reply.DeliveredAt = time.GetUtcNow();
                break;
            case ReplyDeliveryResult.Failed when reply.Status == ConversationMessageStatus.Pending:
                reply.Status = ConversationMessageStatus.Failed;
                break;
            default:
                return new RecordReplyDeliveryResponse(false);
        }

        try
        {
            // The status is a concurrency token: of two racing records only the first changes it.
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new RecordReplyDeliveryResponse(false);
        }

        return new RecordReplyDeliveryResponse(true);
    }
}
