namespace Maiordomus.Application.Features.Memory.SearchObservations;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Limit">Defaults to 10; clamped to 1..20.</param>
public sealed record SearchObservationsRequest(Guid UserId, string? Query, string? Type = null, int? Limit = null);
