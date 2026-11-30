namespace Maiordomus.Infrastructure.Telegram;

public static class TelegramText
{
    /// <summary>Bot API limit for the text of one message.</summary>
    public const int MaxLength = 4096;

    /// <summary>Telegram rejects empty messages; an agent that answered nothing still gets a visible reply.</summary>
    public const string EmptyReply = "(empty reply)";

    /// <summary>Starts the kept end of a text that was too long for one message.</summary>
    public const string CutMarker = "[…] ";

    /// <summary>
    /// <paramref name="header"/> then <paramref name="body"/> as one message of at most <paramref name="max"/>
    /// characters. When it does not fit, the start of the body is dropped and <see cref="CutMarker"/> says so: the
    /// end of a reply is what matters when coming back to a conversation. Never cuts a surrogate pair in two.
    /// </summary>
    public static string KeepEnd(string header, string body, int max = MaxLength)
    {
        if (header.Length + body.Length <= max)
        {
            return header + body;
        }

        var start = body.Length - (max - header.Length - CutMarker.Length);
        if (char.IsLowSurrogate(body[start]))
        {
            start++;
        }

        return header + CutMarker + body[start..];
    }

    /// <summary>
    /// Splits text into messages Telegram accepts, preferring a line break in the second half of each
    /// chunk so paragraphs stay whole, and never cutting a surrogate pair (an emoji) in two.
    /// </summary>
    public static IReadOnlyList<string> Split(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [EmptyReply];
        }

        var chunks = new List<string>();
        var start = 0;
        while (text.Length - start > MaxLength)
        {
            var length = MaxLength;
            var lineBreak = text.LastIndexOf('\n', start + MaxLength - 1, MaxLength);
            if (lineBreak >= start + MaxLength / 2)
            {
                length = lineBreak - start + 1;
            }
            else if (char.IsHighSurrogate(text[start + length - 1]))
            {
                length--;
            }

            chunks.Add(text.Substring(start, length));
            start += length;
        }

        chunks.Add(text[start..]);
        return chunks;
    }
}
