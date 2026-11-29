namespace Maiordomus.Application.Features.Memory.PinObservation;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record PinObservationRequest(Guid UserId, Guid Id, bool Pinned = true);
