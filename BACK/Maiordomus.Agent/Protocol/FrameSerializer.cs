using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maiordomus.Agent.Protocol;

/// <summary>
/// Converts frames to and from the contract JSON. Written by hand rather than with polymorphic
/// attributes because the server may emit <c>type</c> after other properties, and an unknown or
/// malformed frame must be ignored instead of tearing down the connection.
/// </summary>
internal static class FrameSerializer
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Replies carry arbitrary user-facing text; escaping non-ASCII would only bloat frames.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(AgentFrame frame)
    {
        var node = frame switch
        {
            HelloFrame hello => new JsonObject
            {
                ["type"] = "hello",
                ["agentVersion"] = hello.AgentVersion,
                ["claudeVersion"] = hello.ClaudeVersion,
            },
            ReplyFrame reply => new JsonObject
            {
                ["type"] = "reply",
                ["id"] = reply.Id,
                ["text"] = reply.Text,
                ["sessionId"] = reply.SessionId,
            },
            ErrorFrame error => new JsonObject
            {
                ["type"] = "error",
                ["id"] = error.Id,
                ["message"] = error.Message,
            },
            PongFrame => new JsonObject { ["type"] = "pong" },
            _ => throw new ArgumentOutOfRangeException(nameof(frame), frame.GetType().Name, "Unsupported frame."),
        };

        return node.ToJsonString(Options);
    }

    /// <summary>Returns null for anything that is not a well-formed known frame.</summary>
    public static ServerFrame? Deserialize(string json)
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
            "ping" => new PingFrame(),
            "reset" => ReadString(root, "conversationId") is { } conversationId ? new ResetFrame(conversationId) : null,
            "prompt" => ReadPrompt(root),
            _ => null,
        };
    }

    private static PromptFrame? ReadPrompt(JsonObject root)
    {
        var id = ReadString(root, "id");
        var conversationId = ReadString(root, "conversationId");
        var text = ReadString(root, "text");
        if (id is null || conversationId is null || text is null)
        {
            return null;
        }

        var sessionId = ReadString(root, "sessionId");
        return new PromptFrame(id, conversationId, text, string.IsNullOrWhiteSpace(sessionId) ? null : sessionId);
    }

    private static string? ReadString(JsonObject root, string name) =>
        root.TryGetPropertyValue(name, out var value)
        && value is JsonValue jsonValue
        && jsonValue.TryGetValue<string>(out var text)
            ? text
            : null;
}
