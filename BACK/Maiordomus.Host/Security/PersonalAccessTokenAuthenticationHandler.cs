using System.Security.Claims;
using System.Text.Encodings.Web;
using Maiordomus.Application.Features.Tokens.ResolveToken;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Maiordomus.Host.Security;

/// <summary>Authenticates <c>Authorization: Bearer mdt_...</c> against the stored token hashes.</summary>
public sealed class PersonalAccessTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var resolver = Context.RequestServices.GetRequiredService<IResolveTokenHandler>();
        var resolved = await resolver.ExecuteAsync(Context.RequestAborted, new ResolveTokenRequest(header[BearerPrefix.Length..].Trim()));
        if (resolved is null)
        {
            return AuthenticateResult.Fail("Invalid or revoked token.");
        }

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, resolved.UserId.ToString()),
                new Claim(AuthSchemes.TokenIdClaim, resolved.TokenId.ToString())
            ],
            Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }
}
