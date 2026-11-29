namespace Maiordomus.Application.Features.Memory.DeleteObservation;

public interface IDeleteObservationHandler
{
    /// <summary>
    /// Soft-deletes one of the caller's live memories: it leaves search and context, and its topic key
    /// becomes free for a new memory. Another user's or an already deleted memory is not found.
    /// </summary>
    Task<DeleteObservationResponse> ExecuteAsync(CancellationToken ct, DeleteObservationRequest request);
}
