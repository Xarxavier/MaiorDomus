namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="Reconnected">True right after the agent (re)connects: a prompt still in flight is sent again.</param>
public sealed record GetNextPendingPromptRequest(Guid UserId, bool Reconnected);
