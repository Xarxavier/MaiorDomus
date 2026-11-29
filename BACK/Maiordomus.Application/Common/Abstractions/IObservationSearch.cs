using Maiordomus.Application.Common.Entities;

namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Full-text search over one user's live observations. Postgres answers it with a weighted tsvector
/// (plus trigrams for short terms); tests and the Development in-memory database answer it with
/// plain contains matching. Both apply the same boosts (<c>ObservationRanking</c>), so the search
/// handler behaves the same whichever implementation is plugged in.
/// </summary>
public interface IObservationSearch
{
    /// <summary>Matching live observations of <see cref="ObservationSearchQuery.UserId"/>, best first.</summary>
    Task<IReadOnlyList<ObservationSearchHit>> SearchAsync(CancellationToken ct, ObservationSearchQuery query);
}

/// <param name="UserId">The owner; implementations never return another user's rows.</param>
/// <param name="Terms">Lowercased, distinct, letters-and-digits-only terms (<c>SearchTerms.Parse</c>).</param>
/// <param name="Type">Optional type filter, already validated.</param>
/// <param name="Limit">Maximum hits, already clamped.</param>
/// <param name="Now">Reference time for the recency boost.</param>
public sealed record ObservationSearchQuery(Guid UserId, IReadOnlyList<string> Terms, string? Type, int Limit, DateTimeOffset Now);

public sealed record ObservationSearchHit(Observation Observation, double Rank);
