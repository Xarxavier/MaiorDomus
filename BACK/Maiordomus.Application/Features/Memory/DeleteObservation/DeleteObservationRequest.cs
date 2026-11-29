namespace Maiordomus.Application.Features.Memory.DeleteObservation;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record DeleteObservationRequest(Guid UserId, Guid Id);
