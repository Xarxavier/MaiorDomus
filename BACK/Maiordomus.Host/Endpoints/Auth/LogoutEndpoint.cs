using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authentication;

namespace Maiordomus.Host.Endpoints.Auth;

public static class LogoutEndpoint
{
    public static RouteGroupBuilder MapLogout(this RouteGroupBuilder api)
    {
        // Anonymous on purpose: logging out with an already-expired cookie must still clear it.
        api.MapPost("/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(AuthSchemes.Cookie);
            return TypedResults.NoContent();
        });
        return api;
    }
}
