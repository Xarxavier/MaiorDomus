namespace Maiordomus.Application.Features.Memory.GetContext;

/// <param name="Items">Pinned first, then most recently updated.</param>
/// <param name="HasMore">True when more live memories exist than fit the budget; search finds them.</param>
public sealed record GetContextResponse(IReadOnlyList<ObservationSummary> Items, bool HasMore);
