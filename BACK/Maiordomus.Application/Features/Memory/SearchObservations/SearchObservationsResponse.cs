namespace Maiordomus.Application.Features.Memory.SearchObservations;

/// <summary>Best match first.</summary>
public sealed record SearchObservationsResponse(IReadOnlyList<ObservationSummary> Items);
