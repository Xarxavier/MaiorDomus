using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Maiordomus.Host.Security;

/// <summary>
/// Per-IP limits on the anonymous sign-in endpoints: request-code would otherwise let anybody flood
/// inboxes, and verify would let anybody guess codes across addresses faster than the per-code limit.
/// Generous enough for a household behind one address mistyping a few times.
/// </summary>
public static class AuthRateLimits
{
    public const string RequestCodePolicy = "auth-request-code";
    public const string VerifyPolicy = "auth-verify";

    public const int RequestCodePermits = 10;
    public const int VerifyPermits = 20;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    public static IServiceCollection AddAuthRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            AddPerIpPolicy(options, RequestCodePolicy, RequestCodePermits);
            AddPerIpPolicy(options, VerifyPolicy, VerifyPermits);
        });

    private static void AddPerIpPolicy(RateLimiterOptions options, string name, int permits) =>
        // RemoteIpAddress is the client once UseForwardedHeaders has run behind the reverse proxy.
        options.AddPolicy(name, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = Window, QueueLimit = 0 }));
}
