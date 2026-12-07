using System.Text;
using System.Text.Json;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>
/// Reads the stdout of <c>claude -p --output-format stream-json --verbose</c> one line at a time, while the run goes on.
/// Each line is one JSON event: <c>system</c>, <c>assistant</c> (a message whose <c>content</c> blocks are <c>text</c> or
/// <c>tool_use</c>), <c>user</c> (tool results), <c>rate_limit_event</c> and, last, <c>result</c>.
/// </summary>
/// <remarks>
/// Only <c>result</c> lines are kept (<see cref="Accept"/> returns true): the reply is read from them, and they alone count
/// toward the output cap. The name of every <c>tool_use</c> block of an <c>assistant</c> message goes to
/// <paramref name="toolUse"/>, once per block (by its id); nothing else of a line, text or tool input, ever leaves here.
/// Other lines are never fully parsed unless they may carry a tool use: their type is read from the start of the line,
/// and only an <c>assistant</c> line of at most <see cref="MaxParsedChars"/> that mentions <c>"tool_use"</c> is parsed
/// (a huge tool result echoed by Claude costs no JSON parse). Called from one reader thread at a time.
/// </remarks>
internal sealed class ClaudeStreamLines(Action<string> toolUse)
{
    /// <summary>Non-result lines longer than this are skipped unparsed: progress is a courtesy, not worth the memory.</summary>
    public const int MaxParsedChars = 1024 * 1024;

    /// <summary>How much of a line is read to find its top-level <c>type</c>.</summary>
    private const int TypePeekChars = 4096;

    private readonly HashSet<string> _seenBlocks = new(StringComparer.Ordinal);

    public bool Accept(string line)
    {
        if (!line.StartsWith('{'))
        {
            return false;
        }

        // A known non-result type: only a reasonably sized assistant line that may hold a tool use is parsed.
        if (PeekType(line) is { } peeked && peeked != "result")
        {
            if (peeked == "assistant" && line.Length <= MaxParsedChars && line.Contains("\"tool_use\"", StringComparison.Ordinal))
            {
                Parse(line);
            }

            return false;
        }

        // A result line, or a type not found near the start: parsed as a whole, as always.
        return Parse(line) == "result";
    }

    /// <summary>Parses the line, reports its tool uses when it is an assistant message and returns its type (null when invalid).</summary>
    private string? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            if (type == "assistant")
            {
                ReportToolUses(root);
            }

            return type;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The top-level <c>type</c> string read from the first <see cref="TypePeekChars"/> of the line, without parsing
    /// the rest; null when it is not there (or not a string, or the start is not valid JSON).
    /// </summary>
    private static string? PeekType(string line)
    {
        var prefix = line.Length > TypePeekChars ? line.AsSpan(0, TypePeekChars) : line.AsSpan();
        var bytes = new byte[Encoding.UTF8.GetMaxByteCount(prefix.Length)];
        var length = Encoding.UTF8.GetBytes(prefix, bytes);
        var reader = new Utf8JsonReader(bytes.AsSpan(0, length), isFinalBlock: prefix.Length == line.Length, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isType = reader.ValueTextEquals("type"u8);
                if (!reader.Read())
                {
                    return null;
                }

                if (isType)
                {
                    return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }

                if (!reader.TrySkip())
                {
                    return null;
                }
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void ReportToolUses(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "tool_use"
                || !block.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            if (block.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && !_seenBlocks.Add(id.GetString()!))
            {
                continue;
            }

            toolUse(name.GetString()!);
        }
    }
}
