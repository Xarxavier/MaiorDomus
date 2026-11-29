namespace Maiordomus.Application.Common.Security;

/// <summary>Source of every random secret, injected so tests can know the codes they must type.</summary>
public interface ISecretGenerator
{
    /// <summary>A 6-digit sign-in code.</summary>
    string NewLoginCode();

    /// <summary>An invitation code an admin can share by hand.</summary>
    string NewInvitationCode();

    /// <summary>A personal access token, prefixed with <see cref="AccessTokens.Prefix"/>.</summary>
    string NewAccessToken();
}
