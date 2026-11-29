namespace Maiordomus.Application.Features.Notes.SearchNotes;

public interface ISearchNotesHandler
{
    /// <summary>The caller's notes matching the query, newest first, as bounded previews.</summary>
    Task<SearchNotesResponse> ExecuteAsync(CancellationToken ct, SearchNotesRequest request);
}
