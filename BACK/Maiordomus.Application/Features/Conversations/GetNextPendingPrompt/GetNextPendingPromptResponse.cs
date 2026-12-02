namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

/// <param name="Prompt">The prompt to send now, or null when the queue is empty or a prompt is still in flight.</param>
/// <param name="TimedOut">Prompts just failed by the in-flight timeout; the caller tells the user on their chat.</param>
public sealed record GetNextPendingPromptResponse(PendingPrompt? Prompt, IReadOnlyList<FailedPrompt> TimedOut);

/// <param name="SessionId">Claude session to resume, or null to start a new one.</param>
/// <param name="SessionTainted">The session to resume has had email content: the agent must restrict the run.</param>
public sealed record PendingPrompt(Guid Id, Guid ConversationId, string Text, string? SessionId, bool SessionTainted = false);

public sealed record FailedPrompt(Guid Id, string Channel, string ExternalChatId);
