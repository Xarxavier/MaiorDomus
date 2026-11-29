namespace Maiordomus.Application.Features.Memory.GetObservation;

public interface IGetObservationHandler
{
    /// <summary>
    /// One live memory of the caller in full, optionally with its earlier versions. Another user's or a
    /// deleted memory is not found, so ids of other users cannot be probed.
    /// </summary>
    Task<GetObservationResponse> ExecuteAsync(CancellationToken ct, GetObservationRequest request);
}
