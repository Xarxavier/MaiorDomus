namespace Maiordomus.Application.Features.Memory.SaveObservation;

public interface ISaveObservationHandler
{
    /// <summary>
    /// Saves a memory of the caller: redacts <c>&lt;private&gt;</c> blocks first; then a live row with the
    /// same topic key is updated (its previous text kept as a version); else the same content, type and
    /// title saved in the last 15 minutes only bumps the duplicate count; else a new row is inserted.
    /// </summary>
    Task<SaveObservationResponse> ExecuteAsync(CancellationToken ct, SaveObservationRequest request);
}
