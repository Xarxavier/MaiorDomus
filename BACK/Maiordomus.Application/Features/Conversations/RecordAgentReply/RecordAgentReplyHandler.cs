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

        // The transition is saved first, inside the transaction: the status is a concurrency token, so
        // the update only matches while the prompt is still delivered or failed. Of two replies racing
        // for one prompt only the first gets past it; the other changes nothing and reaches no chat.
        await using var transaction = await db.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        prompt.Status = ConversationMessageStatus.Answered;
        prompt.AnsweredAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }

        // A reset after the prompt left means the user asked for a fresh session; this reply must not undo it.
        var resetSinceSent = conversation.ResetAt is { } resetAt && resetAt >= prompt.DeliveredAt;
        if (!resetSinceSent)
        {
            // Taint only ever grows within a session: a clean reply never clears it, a new session starts from the reply.
            var sameSession = string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId == conversation.ClaudeSessionId;
            conversation.SessionTainted = request.Tainted || (sameSession && conversation.SessionTainted);
            if (!string.IsNullOrWhiteSpace(request.SessionId))
            {
                conversation.ClaudeSessionId = request.SessionId;
            }
        }

        conversation.UpdatedAt = now;
        // Replies reach the chat in order: behind an undelivered one (or one still being handed over), this one waits too.
        var queued = await db.Set<ConversationMessage>()
            .AnyAsync(m => m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Outbound
                && m.Status == ConversationMessageStatus.Pending, ct);
        var reply = new ConversationMessage
        {
            Id = Guid.CreateVersion7(now),
            ConversationId = conversation.Id,
            UserId = request.UserId,
            Direction = ConversationMessageDirection.Outbound,
            Text = request.Text,
            // Undelivered (outbound "pending") until RecordReplyDelivery records the hand-over: a later reply can never
            // overtake it, and one the server never got to send is still handed out by the heartbeat.
            Status = ConversationMessageStatus.Pending,
            CreatedAt = now
        };
        db.Set<ConversationMessage>().Add(reply);

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new RecordAgentReplyResponse(conversation.Id, conversation.Channel, conversation.ExternalChatId, request.Text, reply.Id, queued);
    }
}
