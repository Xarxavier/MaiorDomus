using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.RecordAgentError;

public sealed class RecordAgentErrorHandler(IMaiordomusDb db) : IRecordAgentErrorHandler
{
    public async Task<RecordAgentErrorResponse?> ExecuteAsync(CancellationToken ct, RecordAgentErrorRequest request)
    {
        var prompt = await db.Set<ConversationMessage>()
            .AsTracking()
            .SingleOrDefaultAsync(m => m.Id == request.PromptId
                && m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && m.Status == ConversationMessageStatus.Delivered, ct);
        if (prompt is null)
        {
            return null;
        }

        prompt.Status = ConversationMessageStatus.Failed;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Answered or failed meanwhile (the status is a concurrency token): nothing to tell.
            return null;
        }

        var conversation = await db.Set<Conversation>()
            .AsTracking()
            .SingleAsync(c => c.Id == prompt.ConversationId && c.UserId == request.UserId, ct);

        // A failed run may still have put email into the resumed session (it is saved by Claude as it goes).
        var resetSinceSent = conversation.ResetAt is { } resetAt && resetAt >= prompt.DeliveredAt;
        if (request.Tainted && !resetSinceSent && conversation.ClaudeSessionId is not null && !conversation.SessionTainted)
        {
            conversation.SessionTainted = true;
            await db.SaveChangesAsync(ct);
        }

        return new RecordAgentErrorResponse(conversation.Channel, conversation.ExternalChatId, prompt.ChannelMessageId);
    }
}
