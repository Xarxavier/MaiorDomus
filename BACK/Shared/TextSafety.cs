// Shared source, compiled into the agent and the Telegram adapter (linked from their .csproj files): both must make
// attacker-controlled text inert before a person sees it, and keeping one copy keeps the two from drifting apart.
using System.Globalization;
using System.Text;

namespace Maiordomus.Shared;

/// <summary>Removes characters that are invisible or that steer how the rest of the text is displayed.</summary>
internal static class InvisibleText
{
    /// <summary>
    /// Removes characters that render as nothing or steer rendering: control characters (except line breaks and tabs),
    /// format characters (zero-width spaces, bidi overrides, the invisible Unicode tag block U+E0000-U+E007F used to
    /// smuggle hidden instructions), and broken surrogates. What remains is the text a person would actually see.
    /// </summary>
    public static string Strip(string text)
    {
        var result = new StringBuilder(text.Length);
        var hadReplacementChar = text.Contains((char)0xFFFD);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is '\n' or '\t')
            {
                result.Append((char)rune.Value);
                continue;
            }

            if (rune == Rune.ReplacementChar && !hadReplacementChar)
            {
                // A lone surrogate the enumerator replaced: drop it.
                continue;
            }

            if (rune.Value is >= 0xE0000 and <= 0xE007F)
            {
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator)
            {
                continue;
            }

            result.Append(rune);
        }

        return result.ToString();
    }
}

/// <summary>
/// Makes text safe to show in a chat: nothing in it can become a clickable link or a link preview. Linear, no regex:
/// schemes are broken (<c>https://</c> becomes <c>hxxps[:]//</c>, <c>mailto:</c> becomes <c>mailto[:]</c>) and every dot
/// that joins two parts of a host name, a bare domain or an IPv4 address becomes <c>[.]</c>, including the Unicode dots
/// browsers accept in host names. Invisible characters are removed first so they cannot split a domain past this check.
/// </summary>
internal static class LinkDefanger
{
    /// <summary>Schemes that open something without "//": all lose their colon.</summary>
    private static readonly HashSet<string> SlashlessSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "mailto", "tel", "sms", "tg", "ton", "intent", "magnet", "data", "javascript", "vbscript", "callto", "skype",
    };

    /// <summary>Longest scheme name considered; real ones are short, and the bound keeps the scan linear.</summary>
    private const int MaxSchemeLength = 32;

    public static string Defang(string text)
    {
        var visible = InvisibleText.Strip(text);
        var schemesBroken = BreakSchemes(visible);
        return BreakDots(schemesBroken);
    }

    /// <summary>
    /// Defangs only the whitespace-separated tokens that are links (a scheme, <c>www.</c>, or a host followed by a path),
    /// leaving everything else as written: a confirmation must show folder and file names (<c>notes.md</c>) exactly. The
    /// whole text still loses its invisible characters. Linear.
    /// </summary>
    public static string DefangLinks(string text)
    {
        var visible = InvisibleText.Strip(text);
        var result = new StringBuilder(visible.Length + 16);
        var i = 0;
        while (i < visible.Length)
        {
            if (char.IsWhiteSpace(visible[i]))
            {
                result.Append(visible[i++]);
                continue;
            }

            var start = i;
            while (i < visible.Length && !char.IsWhiteSpace(visible[i]))
            {
                i++;
            }

            var token = visible[start..i];
            result.Append(IsLinkLike(token) ? Defang(token) : token);
        }

        return result.ToString();
    }

    private static bool IsLinkLike(string token)
    {
        var core = token.TrimStart('(', '<', '[', '"', '\'', '`');
        if (core.Contains("://", StringComparison.Ordinal) || core.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var colon = core.IndexOf(':');
        if (colon > 0 && SlashlessSchemes.Contains(core[..colon]))
        {
            return true;
        }

        // host.tld/path: a domain-looking first segment followed by a slash.
        var slash = core.IndexOf('/');
        if (slash <= 0)
        {
            return false;
        }

        var labels = core[..slash].Split('.');
        return labels.Length >= 2 && labels.All(l => l.Length > 0 && l.All(c => char.IsLetterOrDigit(c) || c == '-'))
            && labels[^1].Length >= 2 && labels[^1].All(char.IsLetter);
    }

    /// <summary>
    /// Any <c>scheme://</c> (RFC 3986 scheme syntax: a letter, then letters, digits, <c>+ . -</c>; any case) becomes
    /// <c>scheme[:]//</c>, with http and https also turned into hxxp and hxxps; the slash-less schemes in
    /// <see cref="SlashlessSchemes"/> lose their colon (<c>mailto:</c> becomes <c>mailto[:]</c>).
    /// </summary>
    private static string BreakSchemes(string text)
    {
        var result = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == ':' && SchemeBefore(result) is { } schemeStart)
            {
                var scheme = result.ToString(schemeStart, result.Length - schemeStart);
                var hasSlashes = i + 2 < text.Length && text[i + 1] == '/' && text[i + 2] == '/';
                if (hasSlashes || SlashlessSchemes.Contains(scheme))
                {
                    if (scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                    {
                        // "tt" becomes "xx", keeping the case of what was typed.
                        result[schemeStart + 1] = char.IsUpper(result[schemeStart + 1]) ? 'X' : 'x';
                        result[schemeStart + 2] = char.IsUpper(result[schemeStart + 2]) ? 'X' : 'x';
                    }

                    result.Append("[:]");
                    continue;
                }
            }

            result.Append(text[i]);
        }

        return result.ToString();
    }

    /// <summary>Where the scheme that <paramref name="written"/> ends with starts, or null when it does not end with one.</summary>
    private static int? SchemeBefore(StringBuilder written)
    {
        var start = written.Length;
        while (start > 0 && written.Length - start < MaxSchemeLength && IsSchemeChar(written[start - 1]))
        {
            start--;
        }

        // A scheme starts with a letter: skip leading digits and punctuation of the run ("1http://" is "http://").
        while (start < written.Length && !char.IsAsciiLetter(written[start]))
        {
            start++;
        }

        return start < written.Length ? start : null;
    }

    private static bool IsSchemeChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '+' or '.' or '-';

    private static string BreakDots(string text)
    {
        var result = new StringBuilder(text.Length + 32);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (IsDot(c) && i > 0 && i + 1 < text.Length && IsLabelChar(text[i - 1]) && IsLabelChar(text[i + 1])
                && (IsHostLabelStart(text, i + 1) || IsInIpv4(text, i)))
            {
                result.Append("[.]");
                continue;
            }

            result.Append(c);
        }

        return result.ToString();
    }

    /// <summary>ASCII dot plus the ideographic, full-width and half-width dots browsers treat as label separators.</summary>
    private static bool IsDot(char c) => c is '.' or '。' or '．' or '｡';

    private static bool IsLabelChar(char c) => char.IsLetterOrDigit(c) || c is '-' or '_';

    /// <summary>The label after a dot starts with a letter (a TLD or name, IDN and punycode included), not a digit.</summary>
    private static bool IsHostLabelStart(string text, int index) => char.IsLetter(text[index]);

    /// <summary>The dot at <paramref name="dot"/> sits in a run of four dot-separated numbers (an IPv4 address).</summary>
    private static bool IsInIpv4(string text, int dot)
    {
        // Bounded look-around keeps the whole pass linear even on a long run of digits and dots.
        const int Window = 32;
        var start = dot;
        while (start > 0 && dot - start < Window && (char.IsAsciiDigit(text[start - 1]) || IsDot(text[start - 1])))
        {
            start--;
        }

        var end = dot;
        while (end + 1 < text.Length && end - dot < Window && (char.IsAsciiDigit(text[end + 1]) || IsDot(text[end + 1])))
        {
            end++;
        }

        var dots = 0;
        for (var j = start; j <= end; j++)
        {
            if (IsDot(text[j]))
            {
                dots++;
            }
        }

        return dots >= 3;
    }
}
