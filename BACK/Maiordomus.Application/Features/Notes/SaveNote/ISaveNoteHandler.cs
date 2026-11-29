namespace Maiordomus.Application.Features.Notes.SaveNote;

public interface ISaveNoteHandler
{
    /// <summary>
    /// Creates a note, or replaces the title and content of one of the caller's notes when an id is
    /// given. Another user's id is not found, so ids cannot be probed.
    /// </summary>
    Task<SaveNoteResponse> ExecuteAsync(CancellationToken ct, SaveNoteRequest request);
}
