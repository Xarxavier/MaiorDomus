using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.ResetConversation;

/// <summary>
/// <c>/new</c> (and <c>/clear</c> in Assistant mode): every machine's session of the conversation is forgotten, online or
/// not, so none is ever resumed again; the summary goes too, and the context of the next fresh session only shows turns
/// after <see cref="Conversation.ResetAt"/>. Messages and memory stay.
/// </summary>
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

        await using var transaction = await db.BeginTransactionAsync(ct);
        var sessions = await db.Set<ConversationSession>()
            .AsTracking()
            .Where(s => s.ConversationId == conversation.Id && s.UserId == request.UserId)
            .ToListAsync(ct);
        db.Set<ConversationSession>().RemoveRange(sessions);
        var summaries = await db.Set<ConversationSummary>()
            .AsTracking()
            .Where(s => s.ConversationId == conversation.Id && s.UserId == request.UserId)
            .ToListAsync(ct);
        db.Set<ConversationSummary>().RemoveRange(summaries);

        var now = time.GetUtcNow();
        conversation.ClaudeSessionId = null;
        conversation.SessionTainted = false;
        conversation.ResetAt = now;
        conversation.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new ResetConversationResponse(conversation.Id);
    }
}
