using System.Security.Claims;
using Maiordomus.Application.Features.Tokens.RevokeToken;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Tokens;

public static class RevokeTokenEndpoint
{
    public static RouteGroupBuilder MapRevokeToken(this RouteGroupBuilder api)
    {
        api.MapDelete("/tokens/{id:guid}", async (Guid id, ClaimsPrincipal user, IRevokeTokenHandler handler, CancellationToken ct) =>
            {
                await handler.ExecuteAsync(ct, new RevokeTokenRequest(user.GetUserId(), id));
                return TypedResults.NoContent();
            })
            .RequireAuthorization();
        return api;
    }
}
