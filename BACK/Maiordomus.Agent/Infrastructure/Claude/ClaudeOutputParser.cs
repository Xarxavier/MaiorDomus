using System.Text.Json;
using System.Text.RegularExpressions;
using Maiordomus.Agent.Application;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>
/// Reads the single result object printed by <c>claude -p --output-format json</c>
/// (<c>{"type":"result","is_error":false,"result":"...","session_id":"..."}</c>).
/// </summary>
internal static partial class ClaudeOutputParser
{
    public static ClaudeRunResult Parse(string stdout)
    {
        // Today the CLI prints one compact line, but accept a pretty-printed object too.
        if (TryParseObject(stdout.Trim()) is { } whole)
        {
            return whole;
        }

        // The CLI may print warnings before the JSON; the result object is the last line that parses.
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (TryParseObject(line) is { } result)
            {
                return result;
            }
        }

        return ClaudeRunResult.Failure("Claude output was not a JSON result.");
    }

    private static ClaudeRunResult? TryParseObject(string text)
    {
        if (!text.StartsWith('{'))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            return FromResult(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string ParseVersion(string output)
    {
        var match = VersionRegex().Match(output);
        return match.Success ? match.Value : "unknown";
    }

    private static ClaudeRunResult FromResult(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return ClaudeRunResult.Failure("Claude output was not a JSON object.");
        }

        if (root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
        {
            var subtype = root.TryGetProperty("subtype", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : "unknown";
            return ClaudeRunResult.Failure($"Claude reported an error (subtype {subtype}).");
        }

        if (!root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("session_id", out var session) || session.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(session.GetString()))
        {
            return ClaudeRunResult.Failure("Claude output lacked result or session_id.");
        }

        return ClaudeRunResult.Success(result.GetString()!, session.GetString()!);
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?")]
    private static partial Regex VersionRegex();
}
