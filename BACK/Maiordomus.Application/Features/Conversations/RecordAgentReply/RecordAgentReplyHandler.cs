using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

public sealed class RecordAgentReplyHandler(IMaiordomusDb db, TimeProvider time) : IRecordAgentReplyHandler
{
    public async Task<RecordAgentReplyResponse?> ExecuteAsync(CancellationToken ct, RecordAgentReplyRequest request)
    {
        // Only a prompt that was sent to this user's agent can be answered. A late reply to a prompt
        // already failed by the timeout is still worth showing; a second reply is not.
        var prompt = await db.Set<ConversationMessage>()
            .AsTracking()
            .SingleOrDefaultAsync(m => m.Id == request.PromptId
                && m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && (m.Status == ConversationMessageStatus.Delivered || m.Status == ConversationMessageStatus.Failed), ct);
        if (prompt is null)
        {
            return null;
        }

        var conversation = await db.Set<Conversation>()
            .AsTracking()
            .SingleAsync(c => c.Id == prompt.ConversationId && c.UserId == request.UserId, ct);

        var now = time.GetUtcNow();
        prompt.Status = ConversationMessageStatus.Answered;
        prompt.AnsweredAt = now;

        // A reset after the prompt left means the user asked for a fresh session; this reply must not undo it.
        var resetSinceSent = conversation.ResetAt is { } resetAt && resetAt >= prompt.DeliveredAt;
        if (!resetSinceSent && !string.IsNullOrWhiteSpace(request.SessionId))
        {
            conversation.ClaudeSessionId = request.SessionId;
        }

        conversation.UpdatedAt = now;
        db.Set<ConversationMessage>().Add(new ConversationMessage
        {
            Id = Guid.CreateVersion7(now),
            ConversationId = conversation.Id,
            UserId = request.UserId,
            Direction = ConversationMessageDirection.Outbound,
            Text = request.Text,
            // Handed to the channel right after this call; the queue only tracks inbound prompts.
            Status = ConversationMessageStatus.Delivered,
            CreatedAt = now,
            DeliveredAt = now
        });
        await db.SaveChangesAsync(ct);

        return new RecordAgentReplyResponse(conversation.Id, conversation.Channel, conversation.ExternalChatId, request.Text);
    }
}
