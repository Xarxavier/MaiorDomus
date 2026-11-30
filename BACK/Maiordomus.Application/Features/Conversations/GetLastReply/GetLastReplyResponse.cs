namespace Maiordomus.Application.Features.Conversations.GetLastReply;

/// <param name="Text">Untrusted text as the agent sent it; null when there is no reply to show.</param>
public sealed record GetLastReplyResponse(string? Text, DateTimeOffset? At);
