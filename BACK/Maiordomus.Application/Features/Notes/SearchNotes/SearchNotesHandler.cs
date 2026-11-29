using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Notes.SearchNotes;

public sealed class SearchNotesHandler(IMaiordomusDb db) : ISearchNotesHandler
{
    public const int MaxResults = 20;

    /// <summary>
    /// Long enough to answer most questions from the preview alone, short enough that twenty results
    /// stay a small tool reply for the model.
    /// </summary>
    public const int PreviewLength = 500;

    public async Task<SearchNotesResponse> ExecuteAsync(CancellationToken ct, SearchNotesRequest request)
    {
        var notes = db.Set<Note>().Where(n => n.UserId == request.UserId);

        var query = request.Query?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(query))
        {
            notes = notes.Where(n => n.Title.ToLower().Contains(query) || n.Content.ToLower().Contains(query));
        }

        var rows = await notes
            .OrderByDescending(n => n.UpdatedAt)
            .ThenByDescending(n => n.Id)
            .Take(MaxResults)
            .Select(n => new
            {
                n.Id,
                n.Title,
                Preview = n.Content.Substring(0, n.Content.Length > PreviewLength ? PreviewLength : n.Content.Length),
                Truncated = n.Content.Length > PreviewLength,
                n.UpdatedAt
            })
            .ToListAsync(ct);

        return new SearchNotesResponse(rows.Select(r => new NotePreview(r.Id, r.Title, r.Preview, r.Truncated, r.UpdatedAt)).ToList());
    }
}
