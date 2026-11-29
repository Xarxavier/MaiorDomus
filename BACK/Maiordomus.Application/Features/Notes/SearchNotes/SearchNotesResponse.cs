namespace Maiordomus.Application.Features.Notes.SearchNotes;

public sealed record SearchNotesResponse(IReadOnlyList<NotePreview> Items);

/// <param name="Truncated">True when <paramref name="Preview"/> is only the start of the content.</param>
public sealed record NotePreview(Guid Id, string Title, string Preview, bool Truncated, DateTimeOffset UpdatedAt);
