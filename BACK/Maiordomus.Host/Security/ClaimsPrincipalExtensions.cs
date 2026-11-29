using System.Security.Claims;

namespace Maiordomus.Host.Security;

public static class ClaimsPrincipalExtensions
{
    /// <summary>
    /// The authenticated user id, the only user id a handler may act for (never one from a request
    /// body). Both schemes set it. Throws on an unauthenticated principal: endpoints that call this must
    /// require authorization, so reaching it without a user is a programming error, not a client error.
    /// </summary>
    public static Guid GetUserId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? id
            : throw new InvalidOperationException("The request has no authenticated user; require authorization on this endpoint.");

    /// <summary>
    /// The personal access token that authenticated the request, or null for the session cookie. The
    /// agent socket keeps it so revoking the token can close that exact connection.
    /// </summary>
    public static Guid? GetTokenId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(AuthSchemes.TokenIdClaim), out var id) ? id : null;
}
