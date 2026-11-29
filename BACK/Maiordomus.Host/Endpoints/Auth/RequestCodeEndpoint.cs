using Maiordomus.Application.Features.Auth.RequestLoginCode;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Auth;

public static class RequestCodeEndpoint
{
    public sealed record Body(string? Email, string? InvitationCode);

    public static RouteGroupBuilder MapRequestCode(this RouteGroupBuilder api)
    {
        api.MapPost("/auth/request-code", async (Body body, HttpContext context, IRequestLoginCodeHandler handler, CancellationToken ct) =>
            {
                await handler.ExecuteAsync(ct, new RequestLoginCodeRequest(
                    body.Email, body.InvitationCode, context.Connection.RemoteIpAddress?.ToString()));

                // Always 204: the answer must not reveal whether the address can sign in.
                return TypedResults.NoContent();
            })
            .RequireRateLimiting(AuthRateLimits.RequestCodePolicy);
        return api;
    }
}
