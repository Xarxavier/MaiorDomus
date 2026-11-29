namespace Maiordomus.Application.Features.Conversations.ReleasePrompt;

/// <param name="UserId">The prompt's owner.</param>
/// <param name="PromptId">The claimed prompt.</param>
public sealed record ReleasePromptRequest(Guid UserId, Guid PromptId);
