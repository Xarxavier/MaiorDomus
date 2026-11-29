namespace Maiordomus.Application.Features.Memory.PinObservation;

public interface IPinObservationHandler
{
    /// <summary>
    /// Pins (or unpins) one of the caller's live memories. Pinned memories always lead the session
    /// context and get a search boost. Another user's or a deleted memory is not found.
    /// </summary>
    Task<PinObservationResponse> ExecuteAsync(CancellationToken ct, PinObservationRequest request);
}
