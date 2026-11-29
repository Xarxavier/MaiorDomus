using System.Buffers;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>
/// The limits of the terminal bridge protocol (docs/TERMINAL-BRIDGE.md). The agent references no server
/// project, so these mirror the server's rules: the agent checks what the server asks before it reaches
/// a terminal, and cuts what a terminal reports before it reaches the server.
/// </summary>
internal static class BridgeRules
{
    public const int MaxTextLength = 16_000;
    public const int MaxTitleLength = 100;
    public const int MaxReasonLength = 300;
    public const int MaxLabelLength = 64;
    public const int MaxOptions = 9;
    public const int MaxTabs = 50;
    public const int MaxMachineNameLength = 64;
    public const string EscapeChoice = "escape";
    public const int MaxPathLength = 1024;
    public const int MaxOpenTabTitleLength = 64;

    public static readonly IReadOnlySet<string> TerminalErrors = new HashSet<string>(StringComparer.Ordinal)
    {
        "unknown_tab", "remote_disabled", "no_claude", "busy", "invalid", "internal", "not_found",
    };

    /// <summary>Optional; when given, 1-64 characters, not blank, no control characters.</summary>
    public static bool IsValidOpenTabTitle(string? title) =>
        title is null || (title.Length <= MaxOpenTabTitleLength && !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl));

    public static readonly IReadOnlySet<string> States = new HashSet<string>(StringComparer.Ordinal) { "none", "idle", "working", "waiting" };

    private static readonly SearchValues<char> TabIdChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");

    private static readonly SearchValues<char> MachineChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    public static bool IsValidTabId(string? tabId) =>
        tabId is { Length: > 0 and <= 64 } && !tabId.AsSpan().ContainsAnyExcept(TabIdChars);

    public static bool IsValidChoice(string? choice) =>
        choice is EscapeChoice || choice is { Length: 1 } && choice[0] is >= '1' and <= '9';

    /// <summary>Not blank, at most 16 000 characters, no control character except <c>\n</c>, no shell-mode line.</summary>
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
    public static bool HasShellModeLine(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var start = 0;
            while (start < line.Length && (char.IsWhiteSpace(line[start]) || line[start] is '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF'))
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

    public static bool IsValidMachineName(string? name) =>
        name is { Length: > 0 and <= MaxMachineNameLength } && !name.AsSpan().ContainsAnyExcept(MachineChars);

    /// <summary>
    /// A machine name the server accepts from any computer name: characters outside the allowed set
    /// become <c>-</c>, cut to 64. Falls back to <c>default</c> when nothing usable is left.
    /// </summary>
    public static string ToMachineName(string? raw)
    {
        var cleaned = new string([.. (raw ?? string.Empty).Trim().Select(c => MachineChars.Contains(c) ? c : '-')]).Trim('-');
        cleaned = cleaned.Length > MaxMachineNameLength ? cleaned[..MaxMachineNameLength] : cleaned;
        return cleaned.Length == 0 ? "default" : cleaned;
    }

    public static string ErrorCodeOf(string? error) => error is not null && TerminalErrors.Contains(error) ? error : "internal";

    /// <summary>Cuts text without splitting an emoji and drops control characters (line breaks too when <paramref name="singleLine"/>).</summary>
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

        return cleaned[..(char.IsHighSurrogate(cleaned[max - 1]) ? max - 1 : max)];
    }
}
