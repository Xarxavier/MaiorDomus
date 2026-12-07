namespace Maiordomus.Application.Features.Conversations.RecordAgentError;

/// <param name="ChannelMessageId">The user's message on the channel (for a reaction), or null when unknown.</param>
public sealed record RecordAgentErrorResponse(string Channel, string ExternalChatId, string? ChannelMessageId);
