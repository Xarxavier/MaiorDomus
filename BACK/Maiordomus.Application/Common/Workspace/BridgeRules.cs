using System.Buffers;

namespace Maiordomus.Application.Common.Workspace;

/// <summary>
/// The limits of the terminal bridge protocol (docs/TERMINAL-BRIDGE.md) and of the agent frames that
/// carry it. The agent is outside the server's trust boundary, so everything it reports is checked or
/// cut to these sizes before it is kept or shown; commands are checked before they leave the server.
/// The agent applies the same rules on its side.
/// </summary>
public static class BridgeRules
{
    public const string DefaultMachine = "default";
    public const int MaxMachineNameLength = 64;
    public const int MaxTabIdLength = 64;
    public const int MaxTextLength = 16_000;
    public const int MaxTitleLength = 100;
    public const int MaxReasonLength = 300;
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

    /// <summary>
    /// Error codes of the terminal plus the agent's own: no terminal owns the tab, it did not answer, the
    /// folder to open does not exist, a clone destination is taken, or git failed.
    /// </summary>
    public static readonly IReadOnlySet<string> ErrorCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "unknown_tab", "remote_disabled", "no_claude", "busy", "invalid", "internal", "bridge_unavailable", "timeout",
        "not_found", "repo_exists", "clone_failed",
    };

    private static readonly SearchValues<char> RepoSegmentChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    private static readonly SearchValues<char> TabIdChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");

    private static readonly SearchValues<char> MachineChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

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
    /// <c>\n</c>, and no shell-mode line (see <see cref="HasShellModeLine"/>).
    /// </summary>
    public static bool IsValidText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength || HasShellModeLine(text))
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
    /// True when any line, after leading whitespace (zero-width characters included), starts with
    /// <c>!</c>: Claude Code runs such a line as a shell command, which chat must never reach.
    /// </summary>
    public static bool HasShellModeLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var line in text.Split('\n'))
        {
            var start = 0;
            while (start < line.Length && IsLeadingBlank(line[start]))
            {
                start++;
            }

            if (start < line.Length && line[start] == '!')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsLeadingBlank(char c) =>
        char.IsWhiteSpace(c) || c is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF';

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
        BridgeCommandKind.SendText => IsValidTabId(command.TabId) && IsValidText(command.Text),
        BridgeCommandKind.Answer => IsValidTabId(command.TabId) && IsValidChoice(command.Choice),
        BridgeCommandKind.Clear or BridgeCommandKind.Focus => IsValidTabId(command.TabId),
        BridgeCommandKind.OpenTab => IsValidPath(command.Cwd) && IsValidOpenTabTitle(command.Title)
            && (command.Text is null || IsValidText(command.Text)),
        BridgeCommandKind.ResolveClone or BridgeCommandKind.Clone => IsValidCloneUrl(command.Url),
        _ => false,
    };

    /// <summary>
    /// A folder path to hand to the agent: not blank, no surrounding spaces, at most 1 024 characters, no
    /// control character and not starting with <c>-</c>, so it can never read as an option. Whether it is
    /// absolute and exists is checked on the machine, whose path rules the server does not know.
    /// </summary>
    public static bool IsValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= MaxPathLength && path == path.Trim()
        && !path.StartsWith('-') && !path.Any(char.IsControl);

    /// <summary>Optional; when given, 1-64 characters, not blank, no control characters.</summary>
    public static bool IsValidOpenTabTitle(string? title) =>
        title is null || (title.Length <= MaxOpenTabTitleLength && !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl));

    /// <summary>
    /// A repository URL an agent may clone: <c>https://host/owner/repo[.git]</c> written plainly. No
    /// credentials, port, query, fragment, percent-encoding, backslash or whitespace; a DNS host name with
    /// a dot; at least two path segments, each 1-100 letters, digits, <c>.</c>, <c>_</c> or <c>-</c>, never
    /// <c>.</c> or <c>..</c> and never starting with <c>-</c>. The raw text is checked rather than a parsed
    /// <see cref="Uri"/>, because parsing quietly resolves <c>..</c> segments. The agent applies the same rule.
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
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        var segments = rest[(slash + 1)..].TrimEnd('/').Split('/');
        // "owner/.git" would leave no repository name.
        return segments.Length >= 2 && segments.All(IsValidRepoSegment) && segments[^1] != ".git";
    }

    private static bool IsValidRepoSegment(string segment) =>
        segment.Length is > 0 and <= MaxRepoSegmentLength && segment is not ("." or "..") && !segment.StartsWith('-')
        && !segment.AsSpan().ContainsAnyExcept(RepoSegmentChars);

    /// <summary>A known error code, else <c>internal</c>: whatever else the agent says is not shown or logged.</summary>
    public static string ErrorCodeOf(string? error) => error is not null && ErrorCodes.Contains(error) ? error : "internal";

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
}
