using System.Text.Json;
using System.Text.RegularExpressions;
using Maiordomus.Agent.Application;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>
/// Reads the reply from the <c>result</c> event of <c>claude -p --output-format stream-json --verbose</c>
/// (<c>{"type":"result","is_error":false,"result":"...","session_id":"..."}</c>): the last such line of the output. A single
/// result object (the older <c>--output-format json</c>, also pretty-printed) is accepted too.
/// </summary>
internal static partial class ClaudeOutputParser
{
    public static ClaudeRunResult Parse(string stdout)
    {
        // A single result object, as --output-format json prints it, also pretty-printed.
        if (TryParseObject(stdout.Trim()) is { } whole)
        {
            return whole;
        }

        // One event per line: the reply is in the last result line, whatever other events or warnings surround it.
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
            if (!IsResult(doc.RootElement))
            {
                return null;
            }

            return FromResult(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsResult(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "result";

    /// <summary>What Claude prints (on stderr, and in the error result's <c>errors</c>) for <c>--resume</c> of a missing session.</summary>
    public const string SessionNotFoundMessage = "No conversation found with session ID";

    /// <summary>True when <paramref name="text"/> carries Claude's missing-session message; nothing broader, so other failures are never taken for it.</summary>
    public static bool IsSessionNotFound(string text) => text.Contains(SessionNotFoundMessage, StringComparison.Ordinal);

    private static bool ErrorsMentionMissingSession(JsonElement root) =>
        root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
        && errors.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && IsSessionNotFound(e.GetString()!));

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
            var detail = $"Claude reported an error (subtype {subtype}).";
            return ErrorsMentionMissingSession(root) ? ClaudeRunResult.SessionNotFound(detail) : ClaudeRunResult.Failure(detail);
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
