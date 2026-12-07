namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

/// <param name="Prompt">The prompt to send now, or null when the queue is empty or a prompt is still in flight.</param>
/// <param name="TimedOut">Prompts just failed by the in-flight timeout; the caller tells the user on their chat.</param>
public sealed record GetNextPendingPromptResponse(PendingPrompt? Prompt, IReadOnlyList<FailedPrompt> TimedOut);

/// <param name="SessionId">Claude session to resume, or null to start a new one.</param>
/// <param name="SessionTainted">The session to resume has had email content: the agent must restrict the run.</param>
/// <param name="Channel">The conversation's channel, where the user sees that the assistant is working.</param>
/// <param name="ExternalChatId">The conversation's chat on <paramref name="Channel"/>.</param>
public sealed record PendingPrompt(Guid Id, Guid ConversationId, string Text, string? SessionId, bool SessionTainted, string Channel, string ExternalChatId);

/// <param name="ChannelMessageId">The user's message on the channel (for a reaction), or null when unknown.</param>
public sealed record FailedPrompt(Guid Id, string Channel, string ExternalChatId, string? ChannelMessageId);
