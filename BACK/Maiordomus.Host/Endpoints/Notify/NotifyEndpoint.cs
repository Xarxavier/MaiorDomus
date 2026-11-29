using System.Security.Claims;
using System.Threading.RateLimiting;
using Maiordomus.Application.Features.Notifications.SendNotification;
using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;

namespace Maiordomus.Host.Endpoints.Notify;

/// <summary>
/// <c>POST /api/notify</c>: lets the user's local tools (the agent's <c>notify</c> command) push a short
/// text to the user's chat, e.g. when a long build finishes.
/// </summary>
public static class NotifyEndpoint
{
    public const string RatePolicy = "notify-per-user";

    /// <summary>Enough for every finished build of a busy day; a runaway script cannot flood the chat.</summary>
    public const int PermitsPerHour = 30;

    /// <summary>
    /// Personal access token only: it is meant for programs on the user's machine, and a browser session
    /// has the panel instead (and would turn any cross-site trick into chat spam).
    /// </summary>
    private static readonly AuthorizeAttribute TokenOnly = new() { AuthenticationSchemes = AuthSchemes.Token };

    public sealed record Body(string? Text);

    public static IServiceCollection AddNotifyRateLimit(this IServiceCollection services) =>
        // Partitioned by user, not IP: the limit protects the user's chat, and all of a user's machines share it.
        services.Configure<RateLimiterOptions>(options => options.AddPolicy(RatePolicy, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = PermitsPerHour, Window = TimeSpan.FromHours(1), QueueLimit = 0 })));

    public static RouteGroupBuilder MapNotify(this RouteGroupBuilder api)
    {
        api.MapPost("/notify", async (Body body, ClaimsPrincipal user, ISendNotificationHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ExecuteAsync(ct, new SendNotificationRequest(user.GetUserId(), body.Text))))
            .RequireAuthorization(TokenOnly)
            .RequireRateLimiting(RatePolicy);
        return api;
    }
}
