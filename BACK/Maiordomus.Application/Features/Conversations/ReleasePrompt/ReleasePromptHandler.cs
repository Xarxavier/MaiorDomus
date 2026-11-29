using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.ReleasePrompt;

public sealed class ReleasePromptHandler(IMaiordomusDb db) : IReleasePromptHandler
{
    public async Task<bool> ExecuteAsync(CancellationToken ct, ReleasePromptRequest request)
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

        prompt.Status = ConversationMessageStatus.Pending;
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Its status changed meanwhile (answered, failed): nothing to release.
            return false;
        }
    }
}
