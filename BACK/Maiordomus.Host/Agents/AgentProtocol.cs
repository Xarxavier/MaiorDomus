using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maiordomus.Host.Agents;

/// <summary>A frame received from an agent (see docs/ARCHITECTURE.md, "Agent WebSocket").</summary>
public abstract record AgentFrame;

public sealed record AgentHelloFrame(string? AgentVersion, string? ClaudeVersion) : AgentFrame;

public sealed record AgentReplyFrame(Guid Id, string Text, string? SessionId) : AgentFrame;

public sealed record AgentErrorFrame(Guid Id, string? Message) : AgentFrame;

public sealed record AgentPongFrame : AgentFrame;

/// <summary>
/// The server side of the agent protocol. Hand-written JSON, mirroring the agent's serializer, so the
/// property order and null handling stay byte-compatible and an unknown or malformed frame is dropped
/// instead of tearing the connection down.
/// </summary>
public static class AgentProtocol
{
    /// <summary>Versions are only displayed; anything longer is not a real version string.</summary>
    private const int MaxVersionLength = 64;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Prompts carry arbitrary chat text; escaping non-ASCII would only bloat frames.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Prompt(Guid id, Guid conversationId, string text, string? sessionId) =>
        new JsonObject
        {
            ["type"] = "prompt",
            ["id"] = id.ToString(),
            ["conversationId"] = conversationId.ToString(),
            ["text"] = text,
            ["sessionId"] = sessionId,
        }.ToJsonString(Options);

    public static string Reset(Guid conversationId) =>
        new JsonObject { ["type"] = "reset", ["conversationId"] = conversationId.ToString() }.ToJsonString(Options);

    public static string Ping() => new JsonObject { ["type"] = "ping" }.ToJsonString(Options);

    /// <summary>Returns null for anything that is not a well-formed known frame.</summary>
    public static AgentFrame? Parse(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is null)
        {
            return null;
        }

        return ReadString(root, "type") switch
        {
            "hello" => new AgentHelloFrame(Truncate(ReadString(root, "agentVersion")), Truncate(ReadString(root, "claudeVersion"))),
            "reply" => Guid.TryParse(ReadString(root, "id"), out var replyId) && ReadString(root, "text") is { } text
                ? new AgentReplyFrame(replyId, text, ReadString(root, "sessionId"))
                : null,
            "error" => Guid.TryParse(ReadString(root, "id"), out var errorId)
                ? new AgentErrorFrame(errorId, ReadString(root, "message"))
                : null,
            "pong" => new AgentPongFrame(),
            _ => null,
        };
    }

    private static string? Truncate(string? value) =>
        value is { Length: > MaxVersionLength } ? value[..MaxVersionLength] : value;

    private static string? ReadString(JsonObject root, string name) =>
        root.TryGetPropertyValue(name, out var value)
        && value is JsonValue jsonValue
        && jsonValue.TryGetValue<string>(out var text)
            ? text
            : null;
}
