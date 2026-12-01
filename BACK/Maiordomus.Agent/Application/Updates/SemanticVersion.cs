using System.Globalization;

namespace Maiordomus.Agent.Application.Updates;

/// <summary>
/// A semantic version (<c>MAJOR.MINOR.PATCH[-prerelease][+build]</c>) ordered by the SemVer 2.0 precedence
/// rules: build metadata is ignored and a prerelease sorts before its release.
/// </summary>
internal sealed class SemanticVersion : IComparable<SemanticVersion>
{
    private SemanticVersion(long major, long minor, long patch, string[] prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease;
    }

    public long Major { get; }

    public long Minor { get; }

    public long Patch { get; }

    public IReadOnlyList<string> Prerelease { get; }

    /// <summary>Parses <paramref name="text"/>; null for anything that is not a strict semantic version.</summary>
    public static SemanticVersion? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 128)
        {
            return null;
        }

        var value = text.Trim();
        var plus = value.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            if (!AreIdentifiers(value[(plus + 1)..].Split('.'), numericLeadingZeroAllowed: true))
            {
                return null;
            }

            value = value[..plus];
        }

        var prerelease = Array.Empty<string>();
        var dash = value.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..].Split('.');
            if (!AreIdentifiers(prerelease, numericLeadingZeroAllowed: false))
            {
                return null;
            }

            value = value[..dash];
        }

        var core = value.Split('.');
        return core.Length == 3 && TryNumber(core[0], out var major) && TryNumber(core[1], out var minor) && TryNumber(core[2], out var patch)
            ? new SemanticVersion(major, minor, patch, prerelease)
            : null;
    }

    /// <summary>True when <paramref name="candidate"/> is a valid version strictly newer than <paramref name="current"/>.</summary>
    public static bool IsNewer(string? candidate, string? current) =>
        Parse(candidate) is { } newer && Parse(current) is { } installed && newer.CompareTo(installed) > 0;

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0)
        {
            return core;
        }

        // A release outranks any of its prereleases.
        if (Prerelease.Count == 0 || other.Prerelease.Count == 0)
        {
            return other.Prerelease.Count.CompareTo(Prerelease.Count) switch { > 0 => 1, < 0 => -1, _ => 0 };
        }

        for (var i = 0; i < Math.Min(Prerelease.Count, other.Prerelease.Count); i++)
        {
            var compared = CompareIdentifier(Prerelease[i], other.Prerelease[i]);
            if (compared != 0)
            {
                return compared;
            }
        }

        return Prerelease.Count.CompareTo(other.Prerelease.Count);
    }

    public override string ToString() =>
        Prerelease.Count == 0 ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{string.Join('.', Prerelease)}";

    /// <summary>Numeric identifiers compare as numbers and sort before alphanumeric ones, which compare in ASCII order.</summary>
    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
        var rightNumeric = long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);
        return (leftNumeric, rightNumeric) switch
        {
            (true, true) => leftNumber.CompareTo(rightNumber),
            (true, false) => -1,
            (false, true) => 1,
            _ => string.CompareOrdinal(left, right),
        };
    }

    private static bool TryNumber(string part, out long number)
    {
        number = 0;
        return part.Length > 0 && (part.Length == 1 || part[0] != '0') && part.All(char.IsAsciiDigit)
            && long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static bool AreIdentifiers(string[] identifiers, bool numericLeadingZeroAllowed) =>
        identifiers.All(identifier => identifier.Length > 0
            && identifier.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            && (numericLeadingZeroAllowed || !identifier.All(char.IsAsciiDigit) || identifier.Length == 1 || identifier[0] != '0'));
}
