namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="PromptId">The inbound message the agent answers (the prompt frame id).</param>
public sealed record RecordAgentReplyRequest(Guid UserId, Guid PromptId, string Text, string? SessionId);
