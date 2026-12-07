using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

/// <summary>
/// Claims the next prompt to send to the user's agent. At most one prompt per user is in flight
/// (<c>delivered</c>): the agent runs one Claude turn at a time and each turn may resume the session
/// the previous one reported, so sending ahead would resume a stale session.
/// </summary>
public sealed class GetNextPendingPromptHandler(IMaiordomusDb db, TimeProvider time) : IGetNextPendingPromptHandler
{
    /// <summary>How long a prompt may stay in flight before it is failed and the queue moves on.</summary>
    public static readonly TimeSpan InFlightTimeout = TimeSpan.FromMinutes(10);

    public async Task<GetNextPendingPromptResponse> ExecuteAsync(CancellationToken ct, GetNextPendingPromptRequest request)
    {
        var now = time.GetUtcNow();
        var queue = await db.Set<ConversationMessage>()
            .AsTracking()
            .Where(m => m.UserId == request.UserId
                && m.Direction == ConversationMessageDirection.Inbound
                && (m.Status == ConversationMessageStatus.Pending || m.Status == ConversationMessageStatus.Delivered))
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .ToListAsync(ct);

        var timedOut = new List<ConversationMessage>();
        foreach (var inFlight in queue.Where(m => m.Status == ConversationMessageStatus.Delivered))
        {
            if (now - inFlight.DeliveredAt >= InFlightTimeout)
            {
                inFlight.Status = ConversationMessageStatus.Failed;
                timedOut.Add(inFlight);
            }
            else if (request.Reconnected)
            {
                // The connection that carried it is gone; the agent drops such prompts and expects them again.
                inFlight.Status = ConversationMessageStatus.Pending;
            }
        }

        ConversationMessage? next = null;
        if (!queue.Any(m => m.Status == ConversationMessageStatus.Delivered))
        {
            next = queue.FirstOrDefault(m => m.Status == ConversationMessageStatus.Pending);
            if (next is not null)
            {
                next.Status = ConversationMessageStatus.Delivered;
                next.DeliveredAt = now;
            }
        }

        await db.SaveChangesAsync(ct);

        var conversationIds = timedOut.Select(m => m.ConversationId).ToList();
        if (next is not null)
        {
            conversationIds.Add(next.ConversationId);
        }

        if (conversationIds.Count == 0)
        {
            return new GetNextPendingPromptResponse(null, []);
        }

        var conversations = await db.Set<Conversation>()
            .Where(c => c.UserId == request.UserId && conversationIds.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, ct);

        var prompt = next is null
            ? null
            : new PendingPrompt(next.Id, next.ConversationId, next.Text, conversations[next.ConversationId].ClaudeSessionId,
                conversations[next.ConversationId] is { ClaudeSessionId: not null, SessionTainted: true },
                conversations[next.ConversationId].Channel, conversations[next.ConversationId].ExternalChatId);
        var failed = timedOut
            .Select(m => new FailedPrompt(m.Id, conversations[m.ConversationId].Channel, conversations[m.ConversationId].ExternalChatId, m.ChannelMessageId))
            .ToList();
        return new GetNextPendingPromptResponse(prompt, failed);
    }
}
