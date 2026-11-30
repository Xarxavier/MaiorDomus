namespace Maiordomus.Application.Features.Conversations.GetLastReply;

public sealed record GetLastReplyRequest(Guid UserId, string Channel);
