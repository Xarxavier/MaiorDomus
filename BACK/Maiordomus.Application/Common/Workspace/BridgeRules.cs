using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Maiordomus.Application.Common.Workspace;

/// <summary>
/// The limits of the terminal bridge protocol (docs/TERMINAL-BRIDGE.md) and of the agent frames that
/// carry it. The agent is outside the server's trust boundary, so everything it reports is checked or
/// cut to these sizes before it is kept or shown; commands are checked before they leave the server.
/// The agent applies the same rules on its side.
/// </summary>
public static partial class BridgeRules
{
    public const string DefaultMachine = "default";
    public const int MaxMachineNameLength = 64;
    public const int MaxTabIdLength = 64;
    public const int MaxTextLength = 16_000;
    public const int MaxTitleLength = 100;
    public const int MaxReasonLength = 300;

    /// <summary>The user message a terminal reports with a finished turn (<c>turn_finished.prompt</c>); a longer one is dropped.</summary>
    public const int MaxPromptLength = 4000;
    public const int MaxLabelLength = 64;
    public const int MaxOptions = 9;
    public const int MaxTabs = 50;
    public const string EscapeChoice = "escape";

    /// <summary>Folder paths: tab working directories and clone destinations.</summary>
    public const int MaxPathLength = 1024;

    /// <summary>Title of a tab opened from chat, as the terminal accepts it.</summary>
    public const int MaxOpenTabTitleLength = 64;

    public const int MaxUrlLength = 2048;
    public const int MaxRepoSegmentLength = 100;

    /// <summary>A project key: the normalized git remote of a tab's folder.</summary>
    public const int MaxProjectLength = 200;

    /// <summary>
    /// Error codes of the terminal plus the agent's own: no terminal owns the tab, it did not answer, the
    /// folder to open does not exist, a clone destination is taken, or git failed.
    /// </summary>
    public static readonly IReadOnlySet<string> ErrorCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "unknown_tab", "remote_disabled", "no_claude", "busy", "invalid", "internal", "bridge_unavailable", "timeout",
        "not_found", "repo_exists", "clone_failed",
        "update_check_failed", "install_unavailable", "update_unsupported", "target_changed",
    };

    /// <summary>A terminal version as shown in chat: <c>1.12.0</c>, optionally with a short pre-release suffix.</summary>
    public const int MaxVersionLength = 40;

    private static readonly SearchValues<char> RepoSegmentChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    private static readonly SearchValues<char> HostChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789.-");

    private static readonly SearchValues<char> TabIdChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");

    private static readonly SearchValues<char> MachineChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    /// <summary>
    /// A project key as the agent normalizes a git remote: lowercase <c>host/path</c>, no scheme, credentials,
    /// port or <c>.git</c> suffix, e.g. <c>github.com/owner/repo</c>. Anything else is dropped, so a key never
    /// carries a credential the agent failed to strip.
    /// </summary>
    public static bool IsValidProject(string? project) =>
        project is { Length: > 0 and <= MaxProjectLength } && ProjectPattern().IsMatch(project);

    /// <summary>
    /// A version a terminal reported, safe to show: 2-4 dot-separated numbers of at most 6 digits, optionally followed by
    /// <c>-</c> and up to 20 ASCII letters, digits, dots or dashes, at most <see cref="MaxVersionLength"/> characters.
    /// </summary>
    public static bool IsValidVersion(string? version) =>
        version is { Length: > 0 and <= MaxVersionLength } && VersionPattern().IsMatch(version);

    /// <summary>A terminal app name as shown in the update confirmation.</summary>
    public const int MaxAppLength = 40;

    /// <summary>Shown instead of a terminal app name that is not <see cref="IsValidApp"/>.</summary>
    public const string DefaultApp = "terminal";

    /// <summary>A terminal instance: its process id in decimal (1-10 digits, not zero).</summary>
    public static bool IsValidInstance(string? instance) =>
        instance is { Length: > 0 and <= 10 } && instance.All(char.IsAsciiDigit)
        && int.TryParse(instance, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0;

    /// <summary>A terminal app name: 1-40 ASCII letters, digits, spaces, <c>.</c>, <c>_</c> or <c>-</c>, starting with a letter or digit.</summary>
    public static bool IsValidApp(string? app) =>
        app is { Length: > 0 and <= MaxAppLength } && app == app.Trim() && AppPattern().IsMatch(app);

    /// <summary><paramref name="version"/> when <see cref="IsValidVersion"/>, else null.</summary>
    public static string? VersionOrNull(string? version) => IsValidVersion(version) ? version : null;

    public static bool IsValidTabId(string? tabId) =>
        tabId is { Length: > 0 and <= MaxTabIdLength } && !tabId.AsSpan().ContainsAnyExcept(TabIdChars);

    /// <summary>
    /// Machine names are ASCII so they fit an HTTP header and a chat button: letters, digits, <c>.</c>,
    /// <c>_</c> and <c>-</c>, at most 64 characters.
    /// </summary>
    public static bool IsValidMachineName(string? name) =>
        name is { Length: > 0 and <= MaxMachineNameLength } && !name.AsSpan().ContainsAnyExcept(MachineChars);

    /// <summary>The name if valid, else <see cref="DefaultMachine"/> (agents older than multi-machine support send none).</summary>
    public static string MachineNameOrDefault(string? name) => IsValidMachineName(name) ? name! : DefaultMachine;

    public static bool IsValidChoice(string? choice) =>
        choice is EscapeChoice || choice is { Length: 1 } && choice[0] is >= '1' and <= '9';

    /// <summary>
    /// Text the terminal may type: not blank, at most 16 000 characters, no control character except
    /// <c>\n</c>, no invisible format character (see <see cref="HasFormatCharacter"/>) and no shell-mode
    /// line (see <see cref="HasShellModeLine"/>).
    /// </summary>
    public static bool IsValidText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength || HasShellModeLine(text) || HasFormatCharacter(text))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (char.IsControl(c) && c != '\n')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// True when the text holds a Unicode format character (category Cf: bidirectional overrides such as
    /// U+202E, invisible operators such as U+2061, tag characters, a byte order mark...), which can make
    /// what the user reads in a confirmation differ from what is typed. U+200D (zero-width joiner) is the
    /// one exception, because emoji sequences need it; it still counts as blank for <see cref="HasShellModeLine"/>.
    /// </summary>
    public static bool HasFormatCharacter(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value != 0x200D && Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when any line, after leading whitespace and invisible format characters (zero-width ones
    /// included), starts with <c>!</c>: Claude Code runs such a line as a shell command, which chat must never reach.
    /// </summary>
    public static bool HasShellModeLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var line in text.Split('\n'))
        {
            foreach (var rune in line.EnumerateRunes())
            {
                if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
                {
                    continue;
                }

                if (rune.Value == '!')
                {
                    return true;
                }

                break;
            }
        }

        return false;
    }

    /// <summary>
    /// Chat text in the form the protocol accepts: line breaks as <c>\n</c>, tabs as spaces, other
    /// control characters dropped. The result still has to pass <see cref="IsValidText"/> (length).
    /// </summary>
    public static string NormalizeText(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace('\t', ' ');
        return string.Concat(normalized.Where(c => !char.IsControl(c) || c == '\n'));
    }

    public static bool IsValid(BridgeCommand command) => command.Kind switch
    {
        BridgeCommandKind.SendText => IsValidTabId(command.TabId) && IsValidText(command.Text)
            && (command.DeliveryId is null || IsValidTabId(command.DeliveryId)),
        BridgeCommandKind.Answer => IsValidTabId(command.TabId) && IsValidChoice(command.Choice),
        BridgeCommandKind.Clear or BridgeCommandKind.Focus or BridgeCommandKind.LastReply => IsValidTabId(command.TabId),
        BridgeCommandKind.OpenTab => IsValidPath(command.Cwd) && IsValidOpenTabTitle(command.Title)
            && (command.Text is null || IsValidText(command.Text)),
        BridgeCommandKind.ResolveClone or BridgeCommandKind.Clone => IsValidCloneUrl(command.Url),
        BridgeCommandKind.InstallUpdate => command.TabId.Length == 0 && IsValidInstance(command.Instance),
        BridgeCommandKind.UpdateTarget => command.TabId.Length == 0,
        _ => false,
    };

    /// <summary>
    /// A folder path to hand to the agent: not blank, no surrounding spaces, at most 1 024 characters, no
    /// control or format character, and a plain local absolute path: <c>/...</c> (Unix) or <c>X:\...</c> /
    /// <c>X:/...</c> (Windows). Relative and drive-relative paths are refused, and so is anything starting
    /// with two separators: UNC shares (<c>\\host\share</c>, <c>//host/share</c>), whose mere lookup opens a
    /// network connection that can leak the user's Windows credentials, and device or namespace paths
    /// (<c>\\?\</c>, <c>\\.\</c>). Whether the folder exists is checked on the machine; the agent applies
    /// the same rule there before touching the file system.
    /// </summary>
    public static bool IsValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= MaxPathLength && path == path.Trim()
        && !path.Any(char.IsControl) && !HasFormatCharacter(path) && IsLocalAbsolutePath(path);

    private static bool IsLocalAbsolutePath(string path)
    {
        static bool IsSeparator(char c) => c is '/' or '\\';

        if (path[0] == '/')
        {
            return path.Length == 1 || !IsSeparator(path[1]);
        }

        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2]);
    }

    /// <summary>Optional; when given, 1-64 characters, not blank, no control or format characters.</summary>
    public static bool IsValidOpenTabTitle(string? title) =>
        title is null || (title.Length <= MaxOpenTabTitleLength && !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl)
            && !HasFormatCharacter(title));

    /// <summary>
    /// A repository URL an agent may clone: <c>https://host/owner/repo[.git]</c> written plainly. No
    /// credentials, port, query, fragment, percent-encoding, backslash or whitespace; a DNS host name with
    /// a dot, in ASCII only (letters, digits, <c>.</c>, <c>-</c>: an internationalized look-alike such as a
    /// Cyrillic U+0456 in place of <c>i</c> must be written as its <c>xn--</c> form); at least two path segments, each 1-100
    /// letters, digits, <c>.</c>, <c>_</c> or <c>-</c>, never made only of dots, never ending with <c>.</c>
    /// (Windows would drop it and collide with another folder) and never starting with <c>-</c>; the
    /// repository name keeps those rules once <c>.git</c> is stripped. The raw text is checked rather than a
    /// parsed <see cref="Uri"/>, because parsing quietly resolves <c>..</c> segments. The agent applies the same rule.
    /// </summary>
    public static bool IsValidCloneUrl(string? url)
    {
        const string scheme = "https://";
        if (url is null || url.Length > MaxUrlLength || !url.StartsWith(scheme, StringComparison.Ordinal)
            || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return false;
        }

        var rest = url[scheme.Length..];
        if (rest.IndexOfAny(['?', '#', '@', '%', '\\', ':']) >= 0)
        {
            return false;
        }

        var slash = rest.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        var host = rest[..slash];
        if (host.AsSpan().ContainsAnyExcept(HostChars) || Uri.CheckHostName(host) != UriHostNameType.Dns
            || !host.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = rest[(slash + 1)..].TrimEnd('/').Split('/');
        // "owner/.git" would leave no repository name, "owner/rocket..git" one ending with a dot.
        var repo = segments[^1];
        var repoName = repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? repo[..^4] : repo;
        return segments.Length >= 2 && segments.All(IsValidRepoSegment) && IsValidRepoSegment(repoName);
    }

    private static bool IsValidRepoSegment(string segment) =>
        segment.Length is > 0 and <= MaxRepoSegmentLength && segment.Any(c => c != '.') && !segment.EndsWith('.')
        && !segment.StartsWith('-') && !segment.AsSpan().ContainsAnyExcept(RepoSegmentChars);

    /// <summary>A known error code, else <c>internal</c>: whatever else the agent says is not shown or logged.</summary>
    public static string ErrorCodeOf(string? error) => error is not null && ErrorCodes.Contains(error) ? error : "internal";

    /// <summary>
    /// The prompt of a finished turn as the server shows it, or null: a missing, oversized (over
    /// <see cref="MaxPromptLength"/> Unicode code points, never trusted to be cut here) or blank one is dropped. Control
    /// characters except <c>\n</c> and invisible format characters (<see cref="HasFormatCharacter"/>) are removed, tabs become spaces.
    /// </summary>
    public static string? CleanPrompt(string? prompt)
    {
        if (string.IsNullOrEmpty(prompt) || CodePoints(prompt) > MaxPromptLength)
        {
            return null;
        }

        var normalized = NormalizeText(prompt);
        var cleaned = Clean(WithoutFormatCharacters(normalized), normalized.Length, singleLine: false);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    /// <summary>Unicode code points in the text (a lone surrogate counts as one).</summary>
    public static int CodePoints(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }

            count++;
        }

        return count;
    }

    /// <summary>The text without its format characters (category Cf) except U+200D, which emoji sequences need.</summary>
    public static string WithoutFormatCharacters(string text)
    {
        if (!HasFormatCharacter(text))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == 0x200D || Rune.GetUnicodeCategory(rune) != UnicodeCategory.Format)
            {
                builder.Append(rune.ToString());
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Cuts reported text to <paramref name="max"/> characters without splitting an emoji, and drops
    /// control characters (line breaks too when <paramref name="singleLine"/>), so a label can never
    /// forge extra lines in a chat message.
    /// </summary>
    public static string Clean(string? text, int max, bool singleLine = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var cleaned = string.Concat(text.Where(c => !char.IsControl(c) || (!singleLine && c == '\n'))).Trim();
        if (cleaned.Length <= max)
        {
            return cleaned;
        }

        var length = char.IsHighSurrogate(cleaned[max - 1]) ? max - 1 : max;
        return cleaned[..length];
    }

    [GeneratedRegex(@"\A[a-z0-9.-]+(/[a-z0-9._~-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex(@"\A[0-9]{1,6}(\.[0-9]{1,6}){1,3}(-[0-9A-Za-z][0-9A-Za-z.-]{0,19})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9 ._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex AppPattern();
}
