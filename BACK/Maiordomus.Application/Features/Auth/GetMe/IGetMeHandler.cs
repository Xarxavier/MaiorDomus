namespace Maiordomus.Application.Features.Auth.GetMe;

public interface IGetMeHandler
{
    /// <summary>The signed-in user, or null when the account no longer exists (the caller answers 401).</summary>
    Task<GetMeResponse?> ExecuteAsync(CancellationToken ct, GetMeRequest request);
}
