namespace Maiordomus.Application.Features.Notes.DeleteNote;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record DeleteNoteRequest(Guid UserId, Guid NoteId);
