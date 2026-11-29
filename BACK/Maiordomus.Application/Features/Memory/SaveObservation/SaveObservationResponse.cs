namespace Maiordomus.Application.Features.Memory.SaveObservation;

/// <param name="Truncated">True when the content exceeded the cap and was cut, so the caller can split it.</param>
public sealed record SaveObservationResponse(Guid Id, SaveObservationAction Action, int RevisionCount, int DuplicateCount, bool Truncated);

public enum SaveObservationAction
{
    Created,

    /// <summary>A live row with the same topic key was updated; its previous text became a version.</summary>
    Updated,

    /// <summary>The same memory was saved moments ago; only its duplicate count moved.</summary>
    Deduplicated
}
