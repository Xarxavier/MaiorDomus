namespace Maiordomus.Application.Features.Memory.SaveObservation;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="TopicKey">Optional stable key (for example <c>finance/monthly-budget</c>) of an evolving topic.</param>
public sealed record SaveObservationRequest(Guid UserId, string? Type, string? Title, string? Content, string? TopicKey = null);
