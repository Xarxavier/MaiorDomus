using System.Security.Cryptography;
using System.Text;

namespace Maiordomus.Application.Common.Security;

/// <summary>
/// SHA-256 helpers. Secrets (sign-in codes, invitation codes, access tokens) are stored only as
/// lowercase hex hashes: text compares by value in every provider and indexes like any other column.
/// </summary>
public static class TokenHash
{
    public static string Sha256(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Hash of a sign-in code bound to the address it was issued for, so a code issued for one
    /// address can never match a row of another.
    /// </summary>
    public static string LoginCode(string normalizedEmail, string code) => Sha256($"{normalizedEmail}:{code}");

    /// <summary>Constant-time comparison: the time taken must not reveal how many characters matched.</summary>
    public static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));
}
