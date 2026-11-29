namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

/// <summary>Where the reply goes: the chat of the conversation the prompt came from.</summary>
public sealed record RecordAgentReplyResponse(Guid ConversationId, string Channel, string ExternalChatId, string Text);
