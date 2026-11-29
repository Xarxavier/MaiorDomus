namespace Maiordomus.Application.Features.Notes.SaveNote;

/// <param name="Created">False when an existing note was updated.</param>
public sealed record SaveNoteResponse(Guid Id, string Title, string Content, DateTimeOffset UpdatedAt, bool Created);
