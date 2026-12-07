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
/// Called from one reader thread at a time.
/// </remarks>
internal sealed class ClaudeStreamLines(Action<string> toolUse)
{
    private readonly HashSet<string> _seenBlocks = new(StringComparer.Ordinal);

    public bool Accept(string line)
    {
        if (!line.StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type == "assistant")
            {
                ReportToolUses(root);
            }

            return type == "result";
        }
        catch (JsonException)
        {
            return false;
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
