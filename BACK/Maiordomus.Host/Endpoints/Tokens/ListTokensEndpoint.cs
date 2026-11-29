using System.Security.Claims;
using Maiordomus.Application.Features.Tokens.ListTokens;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Tokens;

public static class ListTokensEndpoint
{
    public static RouteGroupBuilder MapListTokens(this RouteGroupBuilder api)
    {
        api.MapGet("/tokens", async (ClaimsPrincipal user, IListTokensHandler handler, CancellationToken ct) =>
                TypedResults.Ok((await handler.ExecuteAsync(ct, new ListTokensRequest(user.GetUserId()))).Items))
            .RequireAuthorization();
        return api;
    }
}
