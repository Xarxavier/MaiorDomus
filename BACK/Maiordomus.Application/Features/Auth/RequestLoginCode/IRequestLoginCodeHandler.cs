namespace Maiordomus.Application.Features.Auth.RequestLoginCode;

public interface IRequestLoginCodeHandler
{
    /// <summary>
    /// Queues a sign-in code when the address may sign in (a user, the bootstrap admin, or a valid
    /// invitation). Completes silently otherwise, so callers cannot learn which addresses exist.
    /// Throws only for a malformed address.
    /// </summary>
    Task<RequestLoginCodeResponse> ExecuteAsync(CancellationToken ct, RequestLoginCodeRequest request);
}
