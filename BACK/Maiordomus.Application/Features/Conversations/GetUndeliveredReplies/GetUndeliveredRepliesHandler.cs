using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;

public sealed class GetUndeliveredRepliesHandler(IMaiordomusDb db, TimeProvider time) : IGetUndeliveredRepliesHandler
{
    /// <summary>A reply that could not be delivered for this long is given up: it would only confuse by now.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);

    public async Task<GetUndeliveredRepliesResponse> ExecuteAsync(CancellationToken ct, GetUndeliveredRepliesRequest request)
    {
        var cutoff = time.GetUtcNow() - MaxAge;
        var undelivered = await db.Set<ConversationMessage>()
            .AsTracking()
            .Where(m => m.Direction == ConversationMessageDirection.Outbound && m.Status == ConversationMessageStatus.Pending
                && (request.UserId == null || m.UserId == request.UserId))
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);
        if (undelivered.Count == 0)
        {
            return new GetUndeliveredRepliesResponse([], []);
        }

        var expired = undelivered.Where(m => m.CreatedAt <= cutoff).ToList();
        foreach (var reply in expired)
        {
            reply.Status = ConversationMessageStatus.Failed;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another writer moved one of them meanwhile; the next run sees the current state.
            return new GetUndeliveredRepliesResponse([], []);
        }

        var conversationIds = undelivered.Select(m => m.ConversationId).Distinct().ToList();
        var conversations = await db.Set<Conversation>()
            .Where(c => conversationIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, ct);

        var kept = undelivered.Where(m => m.CreatedAt > cutoff).ToList();
        var next = kept
            .GroupBy(m => m.UserId)
            .Select(g => g.First())
            .Select(m => new UndeliveredReply(m.Id, m.UserId, conversations[m.ConversationId].Channel, conversations[m.ConversationId].ExternalChatId, m.Text))
            .ToList();
        var gone = expired
            .Select(m => new ExpiredReply(m.Id, m.UserId, conversations[m.ConversationId].Channel, conversations[m.ConversationId].ExternalChatId))
            .ToList();
        return new GetUndeliveredRepliesResponse(next, gone, kept.Count, kept.FirstOrDefault()?.CreatedAt);
    }
}
