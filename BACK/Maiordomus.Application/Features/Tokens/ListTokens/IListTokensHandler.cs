namespace Maiordomus.Application.Features.Tokens.ListTokens;

public interface IListTokensHandler
{
    /// <summary>The caller's live (not revoked) tokens, newest first, without the secrets.</summary>
    Task<ListTokensResponse> ExecuteAsync(CancellationToken ct, ListTokensRequest request);
}
