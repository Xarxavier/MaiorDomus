using System.Buffers;

namespace Maiordomus.Agent.Infrastructure.Workspace;

/// <summary>A repository URL the agent accepted: its host name (lowercase) and path segments, <c>.git</c> stripped from the last.</summary>
internal sealed record CloneSource(string Url, string Host, IReadOnlyList<string> Segments)
{
    public string Owner => Segments[0];

    public string Repo => Segments[^1];
}

/// <summary>
/// Where a repository goes on this machine. The URL is checked as the server checks it (the agent is the
/// last stop before git runs): plain <c>https://host/owner/repo[.git]</c>, no credentials, port, query,
/// fragment, percent-encoding, backslash or whitespace, an ASCII DNS host (no internationalized look-alike),
/// at least two segments of letters, digits, <c>.</c>, <c>_</c>, <c>-</c>, never made only of dots, never ending
/// with <c>.</c> (Windows would drop it and collide with another folder) and never starting with <c>-</c>. The
/// destination comes from the configured layout and must stay inside a local projects root (no UNC or device
/// path) after full path normalization.
/// </summary>
internal static class CloneLayout
{
    public const string GitHubLayout = "{root}/github/{owner}/{repo}";
    public const string OtherHostsLayout = "{root}/{host}/{path}";
    public const int MaxUrlLength = 2048;
    public const int MaxSegmentLength = 100;

    public static readonly IReadOnlyList<string> Placeholders = ["{root}", "{host}", "{owner}", "{repo}", "{path}"];

    private static readonly SearchValues<char> HostChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-");

    private static readonly SearchValues<char> SegmentChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    /// <summary>The URL split into host and segments, or null when it is not one the agent clones.</summary>
    public static CloneSource? Parse(string? url)
    {
        const string scheme = "https://";
        if (url is null || url.Length > MaxUrlLength || !url.StartsWith(scheme, StringComparison.Ordinal)
            || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return null;
        }

        // The raw text is checked, not a parsed Uri: parsing would quietly resolve ".." segments.
        var rest = url[scheme.Length..];
        if (rest.IndexOfAny(['?', '#', '@', '%', '\\', ':']) >= 0)
        {
            return null;
        }

        var slash = rest.IndexOf('/');
        if (slash <= 0)
        {
            return null;
        }

        var host = rest[..slash];
        if (host.AsSpan().ContainsAnyExcept(HostChars) || Uri.CheckHostName(host) != UriHostNameType.Dns
            || !host.Contains('.', StringComparison.Ordinal))
        {
            return null;
        }

        var segments = rest[(slash + 1)..].TrimEnd('/').Split('/').ToList();
        if (segments.Count < 2 || !segments.All(IsValidSegment))
        {
            return null;
        }

        var repo = segments[^1];
        segments[^1] = repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;
        return IsValidSegment(segments[^1]) ? new CloneSource(url, host.ToLowerInvariant(), segments) : null;
    }

    /// <summary>A layout a user may configure: contains <c>{repo}</c> and no placeholder other than the known ones.</summary>
    public static bool IsValidLayout(string layout)
    {
        if (!layout.Contains("{repo}", StringComparison.Ordinal) || layout.Any(char.IsControl))
        {
            return false;
        }

        var stripped = Placeholders.Aggregate(layout, (text, placeholder) => text.Replace(placeholder, string.Empty, StringComparison.Ordinal));
        return !stripped.Contains('{', StringComparison.Ordinal) && !stripped.Contains('}', StringComparison.Ordinal);
    }

    /// <summary>
    /// The full destination folder, or null when it would leave <paramref name="projectsRoot"/> (or be the root
    /// itself). <paramref name="layout"/> null uses <see cref="GitHubLayout"/> for github.com and
    /// <see cref="OtherHostsLayout"/> for any other host.
    /// </summary>
    public static string? Destination(CloneSource source, string projectsRoot, string? layout)
    {
        if (!LocalPaths.IsLocalAbsolute(projectsRoot))
        {
            return null;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectsRoot));
        var template = layout ?? (source.Host == "github.com" ? GitHubLayout : OtherHostsLayout);
        var relative = template
            .Replace("{host}", source.Host, StringComparison.Ordinal)
            .Replace("{owner}", source.Owner, StringComparison.Ordinal)
            .Replace("{repo}", source.Repo, StringComparison.Ordinal)
            .Replace("{path}", string.Join('/', source.Segments), StringComparison.Ordinal);
        if (!relative.StartsWith("{root}", StringComparison.Ordinal))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(root + relative["{root}".Length..].Replace("{root}", string.Empty, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        full = Path.TrimEndingDirectorySeparator(full);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root + Path.DirectorySeparatorChar, comparison) && full.Length > root.Length + 1 ? full : null;
    }

    private static bool IsValidSegment(string segment) =>
        segment.Length is > 0 and <= MaxSegmentLength && segment.Any(c => c != '.') && !segment.EndsWith('.')
        && !segment.StartsWith('-') && !segment.AsSpan().ContainsAnyExcept(SegmentChars);
}
