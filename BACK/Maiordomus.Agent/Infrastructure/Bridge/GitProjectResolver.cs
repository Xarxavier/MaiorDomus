using System.Text.RegularExpressions;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>
/// The project a terminal tab works on: the normalized git remote (<c>host/path</c>, lowercase, no credentials or
/// port) of the repository containing the tab's working directory, so the same repository open on several
/// machines is the same project (docs/TERMINAL-BRIDGE.md). It reads the repository's git config itself, never
/// spawning <c>git</c>, and caches the answer per directory because tab events arrive several times a second.
/// Anything it cannot read or recognize is no project, never an error.
/// </summary>
internal sealed partial class GitProjectResolver(TimeProvider time, TimeSpan? ttl = null, int capacity = GitProjectResolver.DefaultCapacity)
{
    public const int MaxProjectLength = 200;
    public const int DefaultCapacity = 256;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(60);

    private const int MaxConfigBytes = 1024 * 1024;
    private static readonly string[] AllowedSchemes = ["https", "http", "ssh", "git", "git+ssh", "ssh+git"];

    private readonly TimeSpan _ttl = ttl ?? DefaultTtl;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string? Project, DateTimeOffset Expires)> _cache = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^[a-z0-9.-]+(/[a-z0-9._~-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex(@"^\[\s*remote\s+""((?:[^""\\]|\\.)*)""\s*\]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RemoteSection();

    /// <summary>The project of the repository containing <paramref name="cwd"/>, or null when there is none.</summary>
    public string? ProjectOf(string? cwd)
    {
        if (string.IsNullOrEmpty(cwd))
        {
            return null;
        }

        var now = time.GetUtcNow();
        lock (_gate)
        {
            if (_cache.TryGetValue(cwd, out var hit) && hit.Expires > now)
            {
                return hit.Project;
            }
        }

        var project = Resolve(cwd);
        lock (_gate)
        {
            if (_cache.Count >= capacity && !_cache.ContainsKey(cwd))
            {
                foreach (var expired in _cache.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList())
                {
                    _cache.Remove(expired);
                }

                if (_cache.Count >= capacity)
                {
                    _cache.Clear();
                }
            }

            _cache[cwd] = (project, now + _ttl);
        }

        return project;
    }

    /// <summary>
    /// <c>host/path</c> of a network remote: scheme URLs (https, http, ssh, git, git+ssh) and scp-like
    /// <c>[user@]host:path</c>, user info and port dropped, trailing <c>/</c> and <c>.git</c> stripped, lowercase.
    /// Local remotes and anything outside the project pattern or longer than 200 characters are null.
    /// </summary>
    public static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        url = url.Trim();
        string authority;
        string path;
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            if (!AllowedSchemes.Contains(url[..schemeEnd].ToLowerInvariant()))
            {
                return null;
            }

            var rest = url[(schemeEnd + 3)..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                return null;
            }

            authority = rest[..slash];
            path = rest[slash..];
        }
        else
        {
            // scp-like: the first colon comes before any slash; a one-letter host is a Windows drive.
            var colon = url.IndexOf(':');
            var separator = url.IndexOfAny(['/', '\\']);
            if (colon < 0 || (separator >= 0 && separator < colon))
            {
                return null;
            }

            authority = url[..colon];
            path = url[(colon + 1)..];
            if (authority[(authority.LastIndexOf('@') + 1)..].Length < 2)
            {
                return null;
            }
        }

        var host = authority[(authority.LastIndexOf('@') + 1)..];
        var port = host.IndexOf(':');
        if (port >= 0)
        {
            host = host[..port];
        }

        path = path.TrimStart('/').TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4].TrimEnd('/');
        }

        var segments = PathSegments(path);
        if (segments is null)
        {
            return null;
        }

        var project = Canonical(host.ToLowerInvariant(), segments);
        return project.Length <= MaxProjectLength && ProjectPattern().IsMatch(project) ? project : null;
    }

    /// <summary>
    /// Path segments decoded (<c>%20</c> and literal spaces alike), lowercased, and with every character outside
    /// the project pattern turned into <c>-</c>, so <c>My%20Project</c> and <c>My Project</c> both read <c>my-project</c>.
    /// A query, a fragment or a control character is not a repository path: null.
    /// </summary>
    private static string[]? PathSegments(string path)
    {
        if (path.IndexOfAny(['?', '#']) >= 0)
        {
            return null;
        }

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(path);
        }
        catch (UriFormatException)
        {
            decoded = path;
        }

        if (decoded.Any(char.IsControl))
        {
            return null;
        }

        return [.. decoded.ToLowerInvariant().Split('/').Select(segment => string.Concat(segment.Select(c =>
            c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_' or '~' or '-' ? c : '-')))];
    }

    /// <summary>
    /// Azure DevOps serves one repository under several URLs (https on dev.azure.com, ssh with a <c>v3</c> prefix,
    /// the older <c>&lt;org&gt;.visualstudio.com</c>); they all become <c>dev.azure.com/org/project/_git/repo</c>.
    /// </summary>
    private static string Canonical(string host, string[] segments)
    {
        if (host is "ssh.dev.azure.com" or "vs-ssh.visualstudio.com" && segments is ["v3", var sshOrg, var sshProject, var sshRepo])
        {
            return $"dev.azure.com/{sshOrg}/{sshProject}/_git/{sshRepo}";
        }

        if (host.EndsWith(".visualstudio.com", StringComparison.Ordinal) && host != "vs-ssh.visualstudio.com")
        {
            var org = host[..^".visualstudio.com".Length];
            var rest = segments is ["defaultcollection", .. var tail] ? tail : segments;
            if (rest is [var project, "_git", var repo])
            {
                return $"dev.azure.com/{org}/{project}/_git/{repo}";
            }
        }

        return host + "/" + string.Join('/', segments);
    }

    private static string? Resolve(string cwd)
    {
        try
        {
            if (!Path.IsPathFullyQualified(cwd))
            {
                return null;
            }

            for (var folder = new DirectoryInfo(cwd); folder is not null; folder = folder.Parent)
            {
                var dotGit = Path.Combine(folder.FullName, ".git");
                if (Directory.Exists(dotGit))
                {
                    return Normalize(RemoteUrl(ConfigOf(dotGit)));
                }

                if (File.Exists(dotGit))
                {
                    return GitDirOf(dotGit) is { } gitDir ? Normalize(RemoteUrl(ConfigOf(gitDir))) : null;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>The git directory a <c>.git</c> file (worktree or submodule) points at with <c>gitdir: path</c>.</summary>
    private static string? GitDirOf(string dotGitFile)
    {
        var line = File.ReadLines(dotGitFile).FirstOrDefault()?.Trim();
        if (line is null || !line.StartsWith("gitdir:", StringComparison.Ordinal))
        {
            return null;
        }

        var target = line["gitdir:".Length..].Trim();
        return target.Length == 0 ? null : Path.GetFullPath(target, Path.GetDirectoryName(dotGitFile)!);
    }

    /// <summary>A worktree's git directory keeps its config in the common directory named by <c>commondir</c>.</summary>
    private static string ConfigOf(string gitDir)
    {
        var commonDir = Path.Combine(gitDir, "commondir");
        if (File.Exists(commonDir) && File.ReadLines(commonDir).FirstOrDefault()?.Trim() is { Length: > 0 } common)
        {
            gitDir = Path.GetFullPath(common, gitDir);
        }

        return Path.Combine(gitDir, "config");
    }

    /// <summary>The url of remote <c>origin</c>, else of the first remote with a url, in file order.</summary>
    private static string? RemoteUrl(string configPath)
    {
        var config = new FileInfo(configPath);
        if (!config.Exists || config.Length > MaxConfigBytes)
        {
            return null;
        }

        string? remote = null;
        string? first = null;
        foreach (var raw in File.ReadLines(configPath))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                var match = RemoteSection().Match(line);
                remote = match.Success ? match.Groups[1].Value : null;
                continue;
            }

            if (remote is null)
            {
                continue;
            }

            var equals = line.IndexOf('=');
            if (equals < 0 || !line[..equals].Trim().Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var url = Value(line[(equals + 1)..]);
            if (url.Length == 0)
            {
                continue;
            }

            if (remote == "origin")
            {
                return url;
            }

            first ??= url;
        }

        return first;
    }

    /// <summary>A config value: quotes removed, an unquoted <c>#</c> or <c>;</c> starts a comment.</summary>
    private static string Value(string raw)
    {
        var value = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var c in raw.Trim())
        {
            if (c == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && c is '#' or ';')
            {
                break;
            }
            else
            {
                value.Append(c);
            }
        }

        return value.ToString().Trim();
    }
}
