using System.Security.Cryptography;

namespace Maiordomus.Application.Common.Security;

/// <summary>Cryptographically random secrets.</summary>
public sealed class SecretGenerator : ISecretGenerator
{
    // Crockford base32 without the look-alike letters, so a code read aloud or retyped survives.
    private const string InvitationAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";
    private const int InvitationLength = 12;
    private const int AccessTokenBytes = 32;

    public string NewLoginCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public string NewInvitationCode() => RandomNumberGenerator.GetString(InvitationAlphabet, InvitationLength);

    public string NewAccessToken() =>
        AccessTokens.Prefix + Base64UrlEncode(RandomNumberGenerator.GetBytes(AccessTokenBytes));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
