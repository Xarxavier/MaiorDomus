namespace Maiordomus.Application.Features.Conversations.IsPromptInFlight;

public sealed record IsPromptInFlightRequest(Guid UserId, Guid PromptId);
