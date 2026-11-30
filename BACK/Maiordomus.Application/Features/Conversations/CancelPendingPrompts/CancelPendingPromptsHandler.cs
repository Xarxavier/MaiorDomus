using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.CancelPendingPrompts;

public sealed class CancelPendingPromptsHandler(IMaiordomusDb db) : ICancelPendingPromptsHandler
{
    public async Task<CancelPendingPromptsResponse> ExecuteAsync(CancellationToken ct, CancelPendingPromptsRequest request)
    {
        var open = await db.Set<ConversationMessage>()
            .AsTracking()
            .Where(m => m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && (m.Status == ConversationMessageStatus.Pending || m.Status == ConversationMessageStatus.Delivered))
            .ToListAsync(ct);
        foreach (var prompt in open)
        {
            prompt.Status = ConversationMessageStatus.Failed;
        }

        // The relay calls this under the user's queue lock, the one replies and errors are recorded under,
        // so no status changes meanwhile.
        await db.SaveChangesAsync(ct);
        return new CancelPendingPromptsResponse(open.Count);
    }
}
