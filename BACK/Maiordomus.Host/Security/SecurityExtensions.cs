using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Maiordomus.Host.Endpoints.Agent;
using Maiordomus.Host.Endpoints.Notify;

namespace Maiordomus.Host.Security;

public static class SecurityExtensions
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(14);

    /// <summary>Cookie and bearer-token authentication, the admin and cookie-only policies, and the sign-in rate limits.</summary>
    public static IServiceCollection AddMaiordomusSecurity(this IServiceCollection services)
    {
        services.AddAuthentication(AuthSchemes.CookieOrToken)
            .AddPolicyScheme(AuthSchemes.CookieOrToken, null, options =>
                options.ForwardDefaultSelector = context =>
                    context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                        ? AuthSchemes.Token
                        : AuthSchemes.Cookie)
            .AddCookie(AuthSchemes.Cookie, options =>
            {
                options.Cookie.Name = AuthSchemes.CookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                // Strict: the cookie never rides on a cross-site request, which is the CSRF defense of
                // this JSON API (no antiforgery tokens needed).
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.ExpireTimeSpan = SessionLifetime;
                options.SlidingExpiration = true;
                // An API answers status codes; redirecting to a login page would hand fetch() HTML.
                options.Events.OnRedirectToLogin = context => WriteStatus(context, StatusCodes.Status401Unauthorized);
                options.Events.OnRedirectToAccessDenied = context => WriteStatus(context, StatusCodes.Status403Forbidden);
            })
            .AddScheme<AuthenticationSchemeOptions, PersonalAccessTokenAuthenticationHandler>(AuthSchemes.Token, null);

        services.AddScoped<IAuthorizationHandler, AdminRequirementHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.Admin, policy => policy.RequireAuthenticatedUser().AddRequirements(new AdminRequirement()))
            .AddPolicy(AuthPolicies.CookieOnly, policy => policy.AddAuthenticationSchemes(AuthSchemes.Cookie).RequireAuthenticatedUser());

        services.AddAuthRateLimits();
        services.AddNotifyRateLimit();
        services.AddAgentVaultRateLimit();
        return services;
    }

    public static WebApplication UseMaiordomusSecurity(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        return app;
    }

    private static Task WriteStatus(RedirectContext<CookieAuthenticationOptions> context, int status)
    {
        context.Response.StatusCode = status;
        return Task.CompletedTask;
    }
}
