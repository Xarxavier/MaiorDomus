namespace Maiordomus.Application.Features.Notes.DeleteNote;

public interface IDeleteNoteHandler
{
    /// <summary>Removes one of the caller's notes for good. Another user's note is not found.</summary>
    Task<DeleteNoteResponse> ExecuteAsync(CancellationToken ct, DeleteNoteRequest request);
}
