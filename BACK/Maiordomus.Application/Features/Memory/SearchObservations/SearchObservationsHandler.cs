using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Exceptions;

namespace Maiordomus.Application.Features.Memory.SearchObservations;

public sealed class SearchObservationsHandler(IObservationSearch search, TimeProvider time) : ISearchObservationsHandler
{
    public const int DefaultLimit = 10;
    public const int MaxLimit = 20;

    public async Task<SearchObservationsResponse> ExecuteAsync(CancellationToken ct, SearchObservationsRequest request)
    {
        var terms = SearchTerms.Parse(request.Query);
        if (terms.Count == 0)
        {
            throw new BusinessException(ErrorCodes.MemoryQueryRequired);
        }

        string? type = null;
        if (!string.IsNullOrWhiteSpace(request.Type))
        {
            type = ObservationTypes.Normalize(request.Type) ?? throw new BusinessException(ErrorCodes.MemoryInvalidType);
        }

        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var hits = await search.SearchAsync(ct, new ObservationSearchQuery(request.UserId, terms, type, limit, time.GetUtcNow()));

        // The port promises the owner filter; checking again here keeps a faulty adapter from leaking rows.
        return new SearchObservationsResponse(hits
            .Where(h => h.Observation.UserId == request.UserId && h.Observation.DeletedAt == null)
            .Take(limit)
            .Select(h => ObservationSummary.From(h.Observation))
            .ToList());
    }
}
