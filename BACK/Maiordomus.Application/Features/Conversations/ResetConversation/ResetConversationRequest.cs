namespace Maiordomus.Application.Features.Conversations.ResetConversation;

public sealed record ResetConversationRequest(Guid UserId, string Channel);
