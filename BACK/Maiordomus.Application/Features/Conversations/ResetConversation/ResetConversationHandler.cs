using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.ResetConversation;

public sealed class ResetConversationHandler(IMaiordomusDb db, TimeProvider time) : IResetConversationHandler
{
    public async Task<ResetConversationResponse> ExecuteAsync(CancellationToken ct, ResetConversationRequest request)
    {
        var conversation = await db.Set<Conversation>()
            .AsTracking()
            .SingleOrDefaultAsync(c => c.UserId == request.UserId && c.Channel == request.Channel, ct);
        if (conversation is null)
        {
            return new ResetConversationResponse(null);
        }

        var now = time.GetUtcNow();
        conversation.ClaudeSessionId = null;
        conversation.SessionTainted = false;
        conversation.ResetAt = now;
        conversation.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return new ResetConversationResponse(conversation.Id);
    }
}
