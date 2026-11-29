using System.Security.Claims;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Telegram.CreateLinkCode;
using Maiordomus.Host.Security;
using Maiordomus.Infrastructure.Telegram;

namespace Maiordomus.Host.Endpoints.Telegram;

public static class CreateLinkCodeEndpoint
{
    public sealed record Response(string Code, string DeepLink, DateTimeOffset ExpiresAt);

    public static RouteGroupBuilder MapCreateLinkCode(this RouteGroupBuilder api)
    {
        // Cookie only: a leaked agent token must not be able to bind the account to a stranger's chat.
        api.MapPost("/telegram/link-code", async (ClaimsPrincipal user, ITelegramBotInfo bot, ICreateLinkCodeHandler handler, CancellationToken ct) =>
            {
                if (!bot.Enabled)
                {
                    throw new BusinessException(ErrorCodes.TelegramDisabled);
                }

                // Asked before issuing a code, so a Bot API outage does not leave a code nobody can use.
                var username = await bot.GetUsernameAsync(ct) ?? throw new BusinessException(ErrorCodes.TelegramUnavailable);
                var created = await handler.ExecuteAsync(ct, new CreateLinkCodeRequest(user.GetUserId()));
                var deepLink = $"https://t.me/{Uri.EscapeDataString(username)}?start={Uri.EscapeDataString(created.Code)}";
                return TypedResults.Ok(new Response(created.Code, deepLink, created.ExpiresAt));
            })
            .RequireAuthorization(AuthPolicies.CookieOnly);
        return api;
    }
}
