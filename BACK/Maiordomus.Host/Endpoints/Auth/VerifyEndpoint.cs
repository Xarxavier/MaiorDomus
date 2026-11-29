using System.Security.Claims;
using Maiordomus.Application.Features.Auth.VerifyLoginCode;
using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authentication;

namespace Maiordomus.Host.Endpoints.Auth;

public static class VerifyEndpoint
{
    public sealed record Body(string? Email, string? Code);

    public static RouteGroupBuilder MapVerify(this RouteGroupBuilder api)
    {
        api.MapPost("/auth/verify", async (Body body, HttpContext context, IVerifyLoginCodeHandler handler, CancellationToken ct) =>
            {
                var result = await handler.ExecuteAsync(ct, new VerifyLoginCodeRequest(body.Email, body.Code));

                var identity = new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, result.User.Id.ToString())],
                    AuthSchemes.Cookie);
                // Persistent so the session survives a browser restart for its sliding 14 days.
                await context.SignInAsync(AuthSchemes.Cookie, new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });

                return TypedResults.Ok(result);
            })
            .RequireRateLimiting(AuthRateLimits.VerifyPolicy);
        return api;
    }
}
