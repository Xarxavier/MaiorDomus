using System.Security.Claims;
using Maiordomus.Application.Features.Telegram.UnlinkTelegram;
using Maiordomus.Host.Security;

namespace Maiordomus.Host.Endpoints.Telegram;

public static class UnlinkTelegramEndpoint
{
    public static RouteGroupBuilder MapUnlinkTelegram(this RouteGroupBuilder api)
    {
        api.MapDelete("/telegram/link", async (ClaimsPrincipal user, IUnlinkTelegramHandler handler, CancellationToken ct) =>
            {
                await handler.ExecuteAsync(ct, new UnlinkTelegramRequest(user.GetUserId()));
                return TypedResults.NoContent();
            })
            .RequireAuthorization();
        return api;
    }
}
