using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.SaveConversationSummary;

public sealed class SaveConversationSummaryHandler(IMaiordomusDb db, TimeProvider time) : ISaveConversationSummaryHandler
{
    public async Task<SaveConversationSummaryResponse> ExecuteAsync(CancellationToken ct, SaveConversationSummaryRequest request)
    {
        var text = request.Summary?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            throw new BusinessException(ErrorCodes.ConversationSummaryRequired);
        }

        if (text.Length > ConversationSummary.MaxLength)
        {
            throw new BusinessException(ErrorCodes.ConversationSummaryTooLong);
        }

        var prompt = await AssistantConversation.InFlightPromptAsync(db, request.UserId, ct)
            ?? throw new BusinessException(ErrorCodes.ConversationNoCurrentPrompt);

        // A run whose prompt went out before /new belongs to the old conversation: it has no current prompt to summarize.
        var conversation = await db.Set<Conversation>().SingleAsync(c => c.Id == prompt.ConversationId && c.UserId == request.UserId, ct);
        if (conversation.ResetAt is { } resetAt && resetAt >= prompt.DeliveredAt)
        {
            throw new BusinessException(ErrorCodes.ConversationNoCurrentPrompt);
        }

        // The agent already refuses this write tool in a tainted run; the server refuses it too. It knows how the run started
        // (the relay's record of what it sent); without that record any tainted session of the conversation refuses it.
        var tainted = request.Run is { } run && run.PromptId == prompt.Id
            ? run.StartedTainted
            : await db.Set<ConversationSession>().AnyAsync(s => s.ConversationId == prompt.ConversationId && s.UserId == request.UserId && s.Tainted, ct);
        if (tainted)
        {
            throw new BusinessException(ErrorCodes.ConversationSummaryTainted);
        }

        var now = time.GetUtcNow();
        var summary = await db.Set<ConversationSummary>()
            .AsTracking()
            .SingleOrDefaultAsync(s => s.ConversationId == prompt.ConversationId && s.UserId == request.UserId, ct);
        if (summary is null)
        {
            summary = new ConversationSummary { ConversationId = prompt.ConversationId, UserId = request.UserId };
            db.Set<ConversationSummary>().Add(summary);
        }

        summary.Text = text;
        summary.CoversUntilMessageId = prompt.Id;
        summary.CoversUntilAt = prompt.CreatedAt;
        summary.UpdatedAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (db.IsUniqueViolation(ex))
        {
            // Two saves raced to create the row; the other one is as good as this one.
        }

        return new SaveConversationSummaryResponse(now, prompt.CreatedAt);
    }
}
