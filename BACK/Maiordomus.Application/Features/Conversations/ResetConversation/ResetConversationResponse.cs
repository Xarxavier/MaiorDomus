namespace Maiordomus.Application.Features.Conversations.ResetConversation;

/// <param name="ConversationId">The reset conversation, or null when the user has none on that channel yet.</param>
public sealed record ResetConversationResponse(Guid? ConversationId);
