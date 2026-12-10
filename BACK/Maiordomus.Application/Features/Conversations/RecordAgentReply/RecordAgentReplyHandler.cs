using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Shared;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

public sealed class RecordAgentReplyHandler(IMaiordomusDb db, TimeProvider time) : IRecordAgentReplyHandler
{
    /// <summary>Longest session id stored (a check constraint of <c>conversation_sessions</c>); Claude's are 36-character UUIDs.</summary>
    public const int MaxSessionIdLength = 128;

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
        var machine = BridgeRules.MachineNameOrDefault(request.Machine);
        var session = resetSinceSent
            ? null
            : await db.Set<ConversationSession>()
                .AsTracking()
                .SingleOrDefaultAsync(s => s.ConversationId == conversation.Id && s.Machine == machine && s.UserId == request.UserId, ct);

        // Taint only ever grows within a session: a clean reply never clears it, a new session starts from the reply. A reply
        // carrying the agent's mail warning was written by a tainted run whatever the frame said.
        // An id that is missing or not storable counts as the same session, so it can never clear a taint.
        var sessionId = request.SessionId is { Length: > 0 and <= MaxSessionIdLength } id && !string.IsNullOrWhiteSpace(id) ? id : null;
        // A conversation from an older server offers its one legacy id to machines without a row (see the claim); the first
        // reply decides: the same id adopts it with its taint, any other id ends the offer. Both clear the legacy columns.
        var legacy = resetSinceSent ? null : conversation.ClaudeSessionId;
        var sameSession = session is not null
            ? sessionId is null || sessionId == session.ClaudeSessionId
            : legacy is not null && (sessionId is null || sessionId == legacy);
        var tainted = request.Tainted
            || (sameSession && (session?.Tainted ?? conversation.SessionTainted))
            || TaintedReplyWarning.IsOn(request.Text);
        sessionId ??= session is null && sameSession ? legacy : null;
        if (legacy is not null)
        {
            conversation.ClaudeSessionId = null;
            conversation.SessionTainted = false;
        }

        if (session is not null)
        {
            session.ClaudeSessionId = sessionId ?? session.ClaudeSessionId;
            session.Tainted = tainted;
            session.LastTurnAt = now;
            session.UpdatedAt = now;
        }
        else if (!resetSinceSent && sessionId is not null)
        {
            db.Set<ConversationSession>().Add(new ConversationSession
            {
                ConversationId = conversation.Id,
                Machine = machine,
                UserId = request.UserId,
                ClaudeSessionId = sessionId,
                Tainted = tainted,
                LastTurnAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            });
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
            CreatedAt = now,
            // Never shown to a run that starts clean (context, catch-up, history, search).
            Tainted = tainted,
            ReplyToId = prompt.Id
        };
        db.Set<ConversationMessage>().Add(reply);

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        return new RecordAgentReplyResponse(conversation.Id, conversation.Channel, conversation.ExternalChatId, request.Text, reply.Id, queued);
    }
}
