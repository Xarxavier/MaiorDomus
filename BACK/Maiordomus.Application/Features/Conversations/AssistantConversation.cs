using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Conversations;

/// <summary>
/// Which conversation the conversation tools act on. They take no conversation or user id: the user is the token's owner,
/// and the conversation is the one of their in-flight prompt, else their assistant conversation on Telegram.
/// </summary>
public static class AssistantConversation
{
    /// <summary>The user's prompt being answered right now (at most one is in flight), or null.</summary>
    public static Task<ConversationMessage?> InFlightPromptAsync(IMaiordomusDb db, Guid userId, CancellationToken ct) =>
        db.Set<ConversationMessage>()
            .Where(m => m.UserId == userId && m.Direction == ConversationMessageDirection.Inbound && m.Status == ConversationMessageStatus.Delivered)
            .OrderByDescending(m => m.DeliveredAt)
            .FirstOrDefaultAsync(ct);

    public static async Task<Conversation?> FindAsync(IMaiordomusDb db, Guid userId, CancellationToken ct)
    {
        var inFlight = await InFlightPromptAsync(db, userId, ct);
        return inFlight is not null
            ? await db.Set<Conversation>().SingleOrDefaultAsync(c => c.Id == inFlight.ConversationId && c.UserId == userId, ct)
            : await db.Set<Conversation>().SingleOrDefaultAsync(c => c.UserId == userId && c.Channel == ConversationChannels.Telegram, ct);
    }
}
