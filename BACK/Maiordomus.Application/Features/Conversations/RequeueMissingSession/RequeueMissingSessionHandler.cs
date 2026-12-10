using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.RequeueMissingSession;

public sealed class RequeueMissingSessionHandler(IMaiordomusDb db) : IRequeueMissingSessionHandler
{
    public async Task<bool> ExecuteAsync(CancellationToken ct, RequeueMissingSessionRequest request)
    {
        var prompt = await db.Set<ConversationMessage>()
            .AsTracking()
            .SingleOrDefaultAsync(m => m.Id == request.PromptId
                && m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && m.Status == ConversationMessageStatus.Delivered, ct);
        if (prompt is null)
        {
            return false;
        }

        await using var transaction = await db.BeginTransactionAsync(ct);
        // Conditional on the status read (a concurrency token): a reply or a timeout that got there first wins.
        prompt.Status = ConversationMessageStatus.Pending;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }

        var machine = BridgeRules.MachineNameOrDefault(request.Machine);
        var sessions = await db.Set<ConversationSession>()
            .AsTracking()
            .Where(s => s.ConversationId == prompt.ConversationId && s.UserId == request.UserId)
            .ToListAsync(ct);
        db.Set<ConversationSession>().RemoveRange(sessions.Where(s => s.Machine == machine));
        if (sessions.Count == 0)
        {
            // The offered legacy id was not on this machine either: no machine is offered it again.
            var conversation = await db.Set<Conversation>()
                .AsTracking()
                .SingleAsync(c => c.Id == prompt.ConversationId && c.UserId == request.UserId, ct);
            conversation.ClaudeSessionId = null;
            conversation.SessionTainted = false;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
