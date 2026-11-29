using Microsoft.AspNetCore.Authentication.Cookies;

namespace Maiordomus.Host.Security;

/// <summary>Names of the authentication schemes and authorization policies of the API.</summary>
public static class AuthSchemes
{
    /// <summary>Browser session cookie issued by POST /api/auth/verify.</summary>
    public const string Cookie = CookieAuthenticationDefaults.AuthenticationScheme;

    /// <summary><c>Authorization: Bearer mdt_...</c> personal access tokens (agent and MCP).</summary>
    public const string Token = "PersonalAccessToken";

    /// <summary>Default scheme: picks Token when a bearer header is present, Cookie otherwise.</summary>
    public const string CookieOrToken = "CookieOrToken";

    public const string CookieName = "maiordomus_session";

    /// <summary>Claim carrying the id of the token that authenticated the request.</summary>
    public const string TokenIdClaim = "maiordomus:token_id";
}

public static class AuthPolicies
{
    /// <summary>Admin only (bootstrap admin or users flagged is_admin); checked against the database.</summary>
    public const string Admin = "Admin";

    /// <summary>
    /// Session cookie only. Creating a token with a token would let a leaked token mint successors and
    /// survive its own revocation, so it needs the browser session.
    /// </summary>
    public const string CookieOnly = "CookieOnly";
}
