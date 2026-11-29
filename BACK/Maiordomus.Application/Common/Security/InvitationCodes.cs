namespace Maiordomus.Application.Common.Security;

/// <summary>Shared rules for invitation codes: they are typed by people, so casing and spaces are forgiven.</summary>
public static class InvitationCodes
{
    /// <summary>Anything longer was never issued; refused before querying.</summary>
    public const int MaxLength = 32;

    /// <summary>The stored form of a typed code (uppercase, no spaces), or false when it cannot be one.</summary>
    public static bool TryNormalize(string? raw, out string code)
    {
        code = raw?.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant() ?? string.Empty;
        return code.Length is > 0 and <= MaxLength;
    }
}
