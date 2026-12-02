using System.Globalization;
using System.Text;
using MimeKit.Text;

namespace Maiordomus.Agent.Infrastructure.Mail;

/// <summary>
/// Turns mail-derived text into short, inert plain text for Claude. Everything here is linear in the input: mail is
/// attacker-controlled, so no backtracking regex ever runs on it (HTML goes through MimeKit's tokenizer-based converter).
/// </summary>
internal static class MailText
{
    public const string TruncationMarker = "\n[... truncated]";

    /// <summary>
    /// MimeKit's <see cref="HtmlToText"/>: a streaming tokenizer, no backtracking; scripts and styles are dropped. It refuses
    /// absurdly nested documents (an element depth limit); those fall back to <see cref="StripTags"/>, also linear.
    /// </summary>
    public static string HtmlToText(string html)
    {
        try
        {
            return Normalize(new HtmlToText().Convert(html));
        }
        catch (FormatException)
        {
            return Normalize(StripTags(html));
        }
    }

    /// <summary>One pass: drops everything between <c>&lt;</c> and <c>&gt;</c>, then decodes entities.</summary>
    public static string StripTags(string html)
    {
        var text = new StringBuilder(html.Length);
        var inTag = false;
        foreach (var c in html)
        {
            if (inTag)
            {
                inTag = c != '>';
            }
            else if (c == '<')
            {
                inTag = true;
            }
            else
            {
                text.Append(c);
            }
        }

        return System.Net.WebUtility.HtmlDecode(text.ToString());
    }

    /// <summary>Unifies line breaks, trims trailing spaces per line, folds runs of blank lines into one and trims.</summary>
    public static string Normalize(string text)
    {
        var result = new StringBuilder(text.Length);
        var line = new StringBuilder();
        var blankLines = 0;
        var started = false;

        void EndLine()
        {
            var trimmed = line.ToString().TrimEnd();
            line.Clear();
            if (trimmed.Length == 0)
            {
                blankLines++;
                return;
            }

            if (started)
            {
                result.Append(blankLines > 0 ? "\n\n" : "\n");
            }

            result.Append(trimmed);
            started = true;
            blankLines = 0;
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                EndLine();
            }
            else if (c == '\n')
            {
                EndLine();
            }
            else if (char.IsWhiteSpace(c))
            {
                AppendSpace(line);
            }
            else
            {
                line.Append(c);
            }
        }

        EndLine();
        return result.ToString();
    }

    /// <summary>One line of at most <paramref name="max"/> characters, every whitespace run folded to one space.</summary>
    public static string Snippet(string text, int max)
    {
        var line = new StringBuilder(Math.Min(text.Length, max + 1));
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                AppendSpace(line);
            }
            else
            {
                line.Append(c);
            }

            if (line.Length > max)
            {
                break;
            }
        }

        var folded = line.ToString().Trim();
        return folded.Length <= max ? folded : folded[..max].TrimEnd() + "...";
    }

    /// <summary>At most <paramref name="max"/> characters, with a visible marker when cut.</summary>
    public static string Cap(string text, int max) =>
        text.Length <= max ? text : text[..max] + TruncationMarker;

    /// <summary>Invisible and display-steering characters removed (<see cref="Maiordomus.Shared.InvisibleText"/>).</summary>
    public static string StripInvisible(string text) => Maiordomus.Shared.InvisibleText.Strip(text);

    private static void AppendSpace(StringBuilder line)
    {
        if (line.Length > 0 && line[^1] != ' ')
        {
            line.Append(' ');
        }
    }
}
