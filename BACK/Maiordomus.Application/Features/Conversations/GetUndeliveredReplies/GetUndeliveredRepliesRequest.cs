namespace Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;

/// <summary>Undelivered replies; run by the server's heartbeat, never on behalf of a chat.</summary>
/// <param name="UserId">Only this user's replies; null for every user.</param>
public sealed record GetUndeliveredRepliesRequest(Guid? UserId = null);
