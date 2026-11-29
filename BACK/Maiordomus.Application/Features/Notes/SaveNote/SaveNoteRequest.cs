namespace Maiordomus.Application.Features.Notes.SaveNote;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Id">An existing note to replace; null creates a new one.</param>
public sealed record SaveNoteRequest(Guid UserId, Guid? Id, string? Title, string? Content);
