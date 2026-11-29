using System.Security.Claims;
using Maiordomus.Application.Features.Tokens.CreateToken;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Tokens;

public static class CreateTokenEndpoint
{
    public sealed record Body(string? Name);

    public static RouteGroupBuilder MapCreateToken(this RouteGroupBuilder api)
    {
        api.MapPost("/tokens", async (Body body, ClaimsPrincipal user, ICreateTokenHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ExecuteAsync(ct, new CreateTokenRequest(user.GetUserId(), body.Name))))
            .RequireAuthorization(AuthPolicies.CookieOnly);
        return api;
    }
}
