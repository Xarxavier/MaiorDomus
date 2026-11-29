namespace Maiordomus.Application.Features.Memory.GetObservation;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record GetObservationRequest(Guid UserId, Guid Id, bool IncludeHistory = false);
