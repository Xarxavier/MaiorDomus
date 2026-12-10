namespace Maiordomus.Application.Features.Conversations.RequeueMissingSession;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="PromptId">The in-flight prompt whose resumed session the agent did not find.</param>
/// <param name="Machine">The machine of the connection that reported it (never a field of the frame).</param>
public sealed record RequeueMissingSessionRequest(Guid UserId, Guid PromptId, string? Machine);
