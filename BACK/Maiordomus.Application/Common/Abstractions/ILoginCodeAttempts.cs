namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Counts sign-in attempts against a login code atomically. A read-modify-save counter loses updates
/// when guesses arrive in parallel (each request reads the same count), which would let a burst of
/// requests bypass the attempt limit; implementations therefore check and increment in one step.
/// </summary>
public interface ILoginCodeAttempts
{
    /// <summary>
    /// Adds one attempt to the code when it is unconsumed and still below <paramref name="maxAttempts"/>.
    /// False means nothing was counted, so the attempt must be rejected.
    /// </summary>
    Task<bool> TryCountAsync(CancellationToken ct, Guid loginCodeId, int maxAttempts);
}
