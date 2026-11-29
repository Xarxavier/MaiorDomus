namespace Maiordomus.Application.Features.Tokens.CreateToken;

public interface ICreateTokenHandler
{
    /// <summary>Issues a personal access token. The response is the only place the token ever appears.</summary>
    Task<CreateTokenResponse> ExecuteAsync(CancellationToken ct, CreateTokenRequest request);
}
