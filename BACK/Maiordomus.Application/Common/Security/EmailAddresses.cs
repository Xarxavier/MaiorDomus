using System.Net.Mail;

namespace Maiordomus.Application.Common.Security;

/// <summary>
/// The one place that decides what an email address is. Addresses are compared and stored trimmed and
/// lowercase, so the same person can never end up with two accounts that differ only in casing.
/// </summary>
public static class EmailAddresses
{
    /// <summary>RFC 5321 limit for a forward path; anything longer cannot be delivered.</summary>
    public const int MaxLength = 254;

    public static bool TryNormalize(string? raw, out string normalized)
    {
        normalized = string.Empty;
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        // MailAddress also accepts display-name forms ("Name <a@b>"); requiring the parsed address to
        // equal the input keeps only bare addresses.
        if (!MailAddress.TryCreate(value, out var parsed)
            || !string.Equals(parsed.Address, value, StringComparison.Ordinal)
            || !parsed.Host.Contains('.'))
        {
            return false;
        }

        normalized = value.ToLowerInvariant();
        return true;
    }
}
