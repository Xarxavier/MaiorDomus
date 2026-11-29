using System.Security.Claims;
using Maiordomus.Application.Features.Auth.GetMe;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Auth;

public static class MeEndpoint
{
    public static RouteGroupBuilder MapMe(this RouteGroupBuilder api)
    {
        api.MapGet("/me", async Task<IResult> (ClaimsPrincipal user, IGetMeHandler handler, CancellationToken ct) =>
            {
                var me = await handler.ExecuteAsync(ct, new GetMeRequest(user.GetUserId()));
                // A valid cookie of a deleted account is as good as no session.
                return me is null ? TypedResults.Unauthorized() : TypedResults.Ok(me);
            })
            .RequireAuthorization();
        return api;
    }
}
