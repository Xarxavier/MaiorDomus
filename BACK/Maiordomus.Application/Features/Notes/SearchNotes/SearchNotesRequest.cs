namespace Maiordomus.Application.Features.Notes.SearchNotes;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Query">Text to find in the title or content, ignoring case; empty lists the newest notes.</param>
public sealed record SearchNotesRequest(Guid UserId, string? Query);
