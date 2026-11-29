namespace Maiordomus.Application.Features.Memory.SearchObservations;

public interface ISearchObservationsHandler
{
    /// <summary>The caller's best matching live memories as previews (at most 20); get returns the full text.</summary>
    Task<SearchObservationsResponse> ExecuteAsync(CancellationToken ct, SearchObservationsRequest request);
}
