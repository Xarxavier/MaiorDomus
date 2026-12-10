using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Shared;

namespace Maiordomus.Application.Features.Conversations;

/// <summary>Queries over what was said in a conversation, shared by the context builder and the conversation tools.</summary>
public static class ConversationMessages
{
    /// <summary>
    /// A reply written by a run that had email content: flagged, or carrying the agent's mail warning (a row written by an
    /// older server, e.g. after a rollback, has the warning but not the flag). Its text never reaches a clean run.
    /// </summary>
    public static bool IsWithheld(ConversationMessageDirection direction, bool tainted, string text) =>
        direction == ConversationMessageDirection.Outbound && (tainted || TaintedReplyWarning.IsOn(text));

    public static bool IsWithheld(ConversationMessage message) => IsWithheld(message.Direction, message.Tainted, message.Text);

    /// <summary>
    /// What was said in the user's conversation: every reply and every prompt that was answered or failed. Queued and
    /// in-flight prompts (the current one included) are not part of the record yet. With <paramref name="after"/> (the last
    /// reset), only what was said after it: messages created after it, except replies to prompts created before it (a late
    /// answer to the old conversation).
    /// </summary>
    public static IQueryable<ConversationMessage> Said(IMaiordomusDb db, Guid userId, Guid conversationId, DateTimeOffset? after)
    {
        var messages = db.Set<ConversationMessage>();
        return messages
            .Where(m => m.UserId == userId && m.ConversationId == conversationId
                && (m.Direction == ConversationMessageDirection.Outbound
                    || m.Status == ConversationMessageStatus.Answered
                    || m.Status == ConversationMessageStatus.Failed)
                && (after == null
                    || (m.CreatedAt > after
                        && (m.Direction == ConversationMessageDirection.Inbound
                            || m.ReplyToId == null
                            || messages.Any(p => p.Id == m.ReplyToId && p.UserId == userId && p.CreatedAt > after)))));
    }
}
