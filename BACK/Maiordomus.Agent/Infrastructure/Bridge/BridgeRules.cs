using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>
/// The limits of the terminal bridge protocol (docs/TERMINAL-BRIDGE.md). The agent references no server
/// project, so these mirror the server's rules: the agent checks what the server asks before it reaches
/// a terminal, and cuts what a terminal reports before it reaches the server.
/// </summary>
internal static partial class BridgeRules
{
    public const int MaxTextLength = 16_000;
    public const int MaxTitleLength = 100;
    public const int MaxReasonLength = 300;

    /// <summary>The user message a terminal reports with a finished turn (<c>turn_finished.prompt</c>); a longer one is dropped.</summary>
    public const int MaxPromptLength = 4000;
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
        "update_check_failed", "install_unavailable",
    };

    /// <summary>A terminal version as forwarded to the server (the server checks it the same way).</summary>
    public const int MaxVersionLength = 40;

    /// <summary>
    /// A version a terminal reported: 2-4 dot-separated numbers of at most 6 digits, optionally followed by <c>-</c> and up to
    /// 20 ASCII letters, digits, dots or dashes, at most <see cref="MaxVersionLength"/> characters.
    /// </summary>
    public static bool IsValidVersion(string? version) =>
        version is { Length: > 0 and <= MaxVersionLength } && VersionPattern().IsMatch(version);

    /// <summary>A terminal app name as shown in the update confirmation (the server checks it again).</summary>
    public const int MaxAppLength = 40;

    /// <summary>A terminal instance: its process id, in decimal.</summary>
    public static bool IsValidInstance(string? instance) =>
        instance is { Length: > 0 and <= 10 } && instance.All(char.IsAsciiDigit) && int.TryParse(instance, System.Globalization.CultureInfo.InvariantCulture, out var pid) && pid > 0;

    /// <summary><paramref name="version"/> when <see cref="IsValidVersion"/>, else null.</summary>
    public static string? VersionOrNull(string? version) => IsValidVersion(version) ? version : null;

    /// <summary>Optional; when given, 1-64 characters, not blank, no control or format characters.</summary>
    public static bool IsValidOpenTabTitle(string? title) =>
        title is null || (title.Length <= MaxOpenTabTitleLength && !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl)
            && !HasFormatCharacter(title));

    public static readonly IReadOnlySet<string> States = new HashSet<string>(StringComparer.Ordinal) { "none", "idle", "working", "waiting" };

    private static readonly SearchValues<char> TabIdChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-");

    private static readonly SearchValues<char> MachineChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");

    public static bool IsValidTabId(string? tabId) =>
        tabId is { Length: > 0 and <= 64 } && !tabId.AsSpan().ContainsAnyExcept(TabIdChars);

    /// <summary>A server delivery id (a GUID in practice): same characters and length as a tab id.</summary>
    public static bool IsValidDeliveryId(string? deliveryId) => IsValidTabId(deliveryId);

    public static bool IsValidChoice(string? choice) =>
        choice is EscapeChoice || choice is { Length: 1 } && choice[0] is >= '1' and <= '9';

    /// <summary>
    /// Not blank, at most 16 000 characters, no control character except <c>\n</c>, no format character
    /// (<see cref="HasFormatCharacter"/>), no shell-mode line.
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
    /// True when the text holds a Unicode format character (category Cf: bidirectional overrides, invisible
    /// operators, tag characters, a byte order mark...), which can make what the user read differ from what
    /// is typed. U+200D (zero-width joiner) is allowed for emoji sequences; it still counts as blank below.
    /// </summary>
    public static bool HasFormatCharacter(string text)
    {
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
    /// True when any line, after leading whitespace and format characters (zero-width ones included),
    /// starts with <c>!</c>: Claude Code runs such a line as a shell command, which chat must never reach.
    /// </summary>
    public static bool HasShellModeLine(string text)
    {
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
    /// The prompt of a finished turn as the agent forwards it, or null: a missing, oversized (over <see cref="MaxPromptLength"/>
    /// Unicode code points, as the terminal counts them; never cut here, since the terminal says itself when it cut one) or blank
    /// one is dropped. Line breaks become <c>\n</c>, tabs spaces; other control characters and invisible format characters
    /// (<see cref="HasFormatCharacter"/>) are removed.
    /// </summary>
    public static string? CleanPrompt(string? prompt)
    {
        if (string.IsNullOrEmpty(prompt) || CodePoints(prompt) > MaxPromptLength)
        {
            return null;
        }

        var normalized = prompt.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace('\t', ' ');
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

    [GeneratedRegex(@"\A[0-9]{1,6}(\.[0-9]{1,6}){1,3}(-[0-9A-Za-z][0-9A-Za-z.-]{0,19})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
