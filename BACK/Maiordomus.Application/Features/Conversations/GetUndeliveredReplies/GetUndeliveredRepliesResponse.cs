namespace Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;

/// <param name="Next">Per user, the oldest undelivered reply: the one to hand out now (only one, so the order holds).</param>
/// <param name="Expired">Replies given up just now for being older than the cap, for logging (no text).</param>
/// <param name="Count">Undelivered replies still kept (after giving up the expired ones).</param>
/// <param name="OldestCreatedAt">When the oldest of them was recorded; null when there is none.</param>
public sealed record GetUndeliveredRepliesResponse(
    IReadOnlyList<UndeliveredReply> Next,
    IReadOnlyList<ExpiredReply> Expired,
    int Count = 0,
    DateTimeOffset? OldestCreatedAt = null);

/// <param name="Text">Untrusted agent output: delivered, never logged.</param>
public sealed record UndeliveredReply(Guid ReplyId, Guid UserId, string Channel, string ExternalChatId, string Text);

public sealed record ExpiredReply(Guid ReplyId, Guid UserId, string Channel, string ExternalChatId);
