namespace Maiordomus.Application.Features.Conversations.RecordAgentError;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="PromptId">The prompt frame id the error refers to.</param>
/// <param name="Tainted">The failed run had email content in its context: the resumed session must stay restricted.</param>
/// <param name="Machine">The machine of the connection that sent the error; null counts as the default machine.</param>
public sealed record RecordAgentErrorRequest(Guid UserId, Guid PromptId, bool Tainted = false, string? Machine = null);
