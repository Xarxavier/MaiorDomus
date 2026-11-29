namespace Maiordomus.Application.Features.Conversations.RecordAgentError;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="PromptId">The prompt frame id the error refers to.</param>
public sealed record RecordAgentErrorRequest(Guid UserId, Guid PromptId);
