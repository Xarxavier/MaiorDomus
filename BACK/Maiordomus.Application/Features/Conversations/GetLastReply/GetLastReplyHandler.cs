using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.GetLastReply;

public sealed class GetLastReplyHandler(IMaiordomusDb db) : IGetLastReplyHandler
{
    public async Task<GetLastReplyResponse> ExecuteAsync(CancellationToken ct, GetLastReplyRequest request)
    {
        var conversation = await db.Set<Conversation>()
            .Where(c => c.UserId == request.UserId && c.Channel == request.Channel)
            .Select(c => new { c.Id, c.ResetAt })
            .SingleOrDefaultAsync(ct);
        if (conversation is null)
        {
            return new GetLastReplyResponse(null, null);
        }

        var reply = await db.Set<ConversationMessage>()
            .Where(m => m.ConversationId == conversation.Id && m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Outbound
                && (conversation.ResetAt == null || m.CreatedAt >= conversation.ResetAt))
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => new { m.Text, m.CreatedAt })
            .FirstOrDefaultAsync(ct);
        return reply is null ? new GetLastReplyResponse(null, null) : new GetLastReplyResponse(reply.Text, reply.CreatedAt);
    }
}
