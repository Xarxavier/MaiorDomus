namespace Maiordomus.Application.Common.Security;

/// <summary>Format rules of personal access tokens.</summary>
public static class AccessTokens
{
    /// <summary>
    /// Recognizable prefix: secret scanners and humans can tell a leaked Maiordomus token at a glance,
    /// and the bearer scheme can ignore other kinds of bearer credentials cheaply.
    /// </summary>
    public const string Prefix = "mdt_";

    /// <summary>Anything longer was not issued here; refused before hashing or querying.</summary>
    public const int MaxLength = 128;

    public static bool LooksValid(string? token) =>
        token is { Length: > 4 and <= MaxLength } && token.StartsWith(Prefix, StringComparison.Ordinal);
}
