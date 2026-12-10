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
            HelloFrame hello => Hello(hello),
            BridgeTabsFrame tabs => new JsonObject
            {
                ["type"] = "bridge_tabs",
                ["machine"] = tabs.Machine,
                ["bridges"] = tabs.Bridges,
                ["tabs"] = new JsonArray([.. tabs.Tabs.Select(Tab)]),
            },
            BridgeTurnFinishedFrame turn => TurnFinished(turn),
            BridgeNeedsYouFrame needs => new JsonObject
            {
                ["type"] = "bridge_needs_you",
                ["machine"] = needs.Machine,
                ["tabId"] = needs.TabId,
                ["title"] = needs.Title,
                ["reason"] = needs.Reason,
                ["options"] = new JsonArray([.. needs.Options.Select(o => (JsonNode)new JsonObject { ["choice"] = o.Choice, ["label"] = o.Label })]),
            },
            BridgeSendDroppedFrame dropped => SendDropped(dropped),
            BridgeResultFrame result => Result(result),
            BridgeTerminalUpdateFrame update => TerminalUpdate(update),
            ReplyFrame reply => WithTaint(new JsonObject
            {
                ["type"] = "reply",
                ["id"] = reply.Id,
                ["text"] = reply.Text,
                ["sessionId"] = reply.SessionId,
            }, reply.Tainted),
            ErrorFrame error => WithTaint(new JsonObject
            {
                ["type"] = "error",
                ["id"] = error.Id,
                ["message"] = error.Message,
            }, error.Tainted),
            PongFrame => new JsonObject { ["type"] = "pong" },
            ProgressFrame progress => new JsonObject { ["type"] = "progress", ["id"] = progress.Id, ["tool"] = progress.Tool },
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
            "work_enabled" => new WorkStateFrame(true),
            "work_disabled" => new WorkStateFrame(false),
            "sleep" => new SleepFrame(),
            "cancel" => ReadString(root, "id") is { } cancelId ? new CancelFrame(cancelId) : null,
            "reset" => ReadString(root, "conversationId") is { } conversationId ? new ResetFrame(conversationId) : null,
            "prompt" => ReadPrompt(root),
            "bridge_send_text" => ReadBridgeCommand(root, BridgeCommandKind.SendText),
            "bridge_clear" => ReadBridgeCommand(root, BridgeCommandKind.Clear),
            "bridge_answer" => ReadBridgeCommand(root, BridgeCommandKind.Answer),
            "bridge_focus" => ReadBridgeCommand(root, BridgeCommandKind.Focus),
            "bridge_last_reply" => ReadBridgeCommand(root, BridgeCommandKind.LastReply),
            "bridge_install_update" => ReadString(root, "id") is { } updateId
                ? new BridgeCommandFrame(updateId, BridgeCommandKind.InstallUpdate, string.Empty, null, null, Instance: ReadString(root, "instance"))
                : null,
            "bridge_update_target" => ReadString(root, "id") is { } targetId
                ? new BridgeCommandFrame(targetId, BridgeCommandKind.UpdateTarget, string.Empty, null, null)
                : null,
            "bridge_open_tab" => ReadString(root, "id") is { } openId && ReadString(root, "cwd") is { } cwd
                ? new BridgeCommandFrame(openId, BridgeCommandKind.OpenTab, string.Empty, ReadString(root, "prompt"), null, cwd, ReadString(root, "title"),
                    root["claude"] is JsonValue claude && claude.TryGetValue<bool>(out var start) && start)
                : null,
            "workspace_resolve" => ReadWorkspaceCommand(root, WorkspaceCommandKind.Resolve),
            "workspace_clone" => ReadWorkspaceCommand(root, WorkspaceCommandKind.Clone),
            _ => null,
        };
    }

    private static JsonObject Hello(HelloFrame hello)
    {
        var node = new JsonObject
        {
            ["type"] = "hello",
            ["agentVersion"] = hello.AgentVersion,
            ["claudeVersion"] = hello.ClaudeVersion,
        };
        if (hello.Machine is not null)
        {
            node["machine"] = hello.Machine;
        }

        if (hello.Capabilities is not null)
        {
            node["capabilities"] = new JsonArray([.. hello.Capabilities.Select(c => (JsonNode)JsonValue.Create(c))]);
        }

        return node;
    }

    /// <summary>The prompt fields go only with a prompt; <c>promptTruncated</c> only when true, <c>deliveryId</c> only when known.</summary>
    private static JsonObject TurnFinished(BridgeTurnFinishedFrame turn)
    {
        var node = new JsonObject
        {
            ["type"] = "bridge_turn_finished",
            ["machine"] = turn.Machine,
            ["tabId"] = turn.TabId,
            ["title"] = turn.Title,
            ["durationMs"] = turn.DurationMs,
            ["text"] = turn.Text,
        };
        if (turn.Prompt is { } prompt)
        {
            node["prompt"] = prompt.Text;
            node["promptSource"] = prompt.Source;
            if (prompt.Truncated)
            {
                node["promptTruncated"] = true;
            }

            if (prompt.DeliveryId is not null)
            {
                node["deliveryId"] = prompt.DeliveryId;
            }
        }

        return node;
    }

    private static JsonObject SendDropped(BridgeSendDroppedFrame dropped)
    {
        var node = new JsonObject
        {
            ["type"] = "bridge_send_dropped",
            ["machine"] = dropped.Machine,
            ["tabId"] = dropped.TabId,
            ["title"] = dropped.Title,
        };
        if (dropped.DeliveryId is not null)
        {
            node["deliveryId"] = dropped.DeliveryId;
        }

        return node;
    }

    private static JsonNode Tab(TerminalTab tab)
    {
        var claude = new JsonObject { ["state"] = tab.State };
        if (tab.Reason is not null)
        {
            claude["reason"] = tab.Reason;
        }

        var node = new JsonObject
        {
            ["tabId"] = tab.TabId,
            ["title"] = tab.Title,
            ["focused"] = tab.Focused,
            ["remote"] = tab.Remote,
            ["claude"] = claude,
        };
        if (tab.Cwd is not null)
        {
            node["cwd"] = tab.Cwd;
        }

        if (tab.Project is not null)
        {
            node["project"] = tab.Project;
        }

        if (tab.DeliveryIds)
        {
            node["deliveryIds"] = true;
        }

        return node;
    }

    private static JsonObject Result(BridgeResultFrame result)
    {
        var node = new JsonObject { ["type"] = "bridge_result", ["id"] = result.Id, ["ok"] = result.Ok };
        if (!result.Ok)
        {
            node["error"] = result.Error;
        }

        if (result.Path is not null || result.TabId is not null || result.Exists is not null || result.Text is not null || result.Update is not null
            || result.Target is not null)
        {
            var details = new JsonObject();
            if (result.Target is { } target)
            {
                details["instance"] = target.Instance;
                details["app"] = target.App;
                AddIfSet(details, "version", target.Version);
                details["focused"] = target.Focused;
            }

            if (result.Update is { } update)
            {
                details["status"] = update.Status;
                AddIfSet(details, "from", update.From);
                AddIfSet(details, "to", update.To);
                AddIfSet(details, "version", update.Version);
                AddIfSet(details, "restart", update.Restart);
            }

            if (result.Path is not null)
            {
                details["path"] = result.Path;
            }

            if (result.Exists is { } exists)
            {
                details["exists"] = exists;
            }

            if (result.TabId is not null)
            {
                details["tabId"] = result.TabId;
            }

            if (result.Text is not null)
            {
                details["text"] = result.Text;
            }

            node["result"] = details;
        }

        return node;
    }

    private static JsonObject TerminalUpdate(BridgeTerminalUpdateFrame update)
    {
        var node = new JsonObject
        {
            ["type"] = "bridge_terminal_update",
            ["machine"] = update.Machine,
            ["instance"] = update.Instance,
            ["status"] = update.Status,
        };
        AddIfSet(node, "version", update.Version);
        return node;
    }

    private static void AddIfSet(JsonObject node, string name, string? value)
    {
        if (value is not null)
        {
            node[name] = value;
        }
    }

    private static BridgeCommandFrame? ReadBridgeCommand(JsonObject root, BridgeCommandKind kind) =>
        ReadString(root, "id") is { } id && ReadString(root, "tabId") is { } tabId
            ? new BridgeCommandFrame(id, kind, tabId, ReadString(root, "text"), ReadString(root, "choice"),
                DeliveryId: kind == BridgeCommandKind.SendText ? ReadString(root, "deliveryId") : null)
            : null;

    private static WorkspaceCommandFrame? ReadWorkspaceCommand(JsonObject root, WorkspaceCommandKind kind) =>
        ReadString(root, "id") is { } id && ReadString(root, "url") is { } url ? new WorkspaceCommandFrame(id, kind, url) : null;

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
        // Absent from servers before 0.7.0 agents existed: the prompt then runs exactly as before.
        return new PromptFrame(
            id,
            conversationId,
            text,
            string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
            IsTrue(root, "sessionTainted"),
            ReadString(root, "context") is { Length: > 0 } context ? context : null,
            ReadString(root, "catchUp") is { Length: > 0 } catchUp ? catchUp : null,
            IsTrue(root, "summaryDue"),
            IsTrue(root, "requeueOnMissingSession"));
    }

    private static bool IsTrue(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>Adds <c>"tainted": true</c> only when set, so frames of clean runs stay byte-identical to older agents'.</summary>
    private static JsonObject WithTaint(JsonObject frame, bool tainted)
    {
        if (tainted)
        {
            frame["tainted"] = true;
        }

        return frame;
    }

    private static string? ReadString(JsonObject root, string name) =>
        root.TryGetPropertyValue(name, out var value)
        && value is JsonValue jsonValue
        && jsonValue.TryGetValue<string>(out var text)
            ? text
            : null;
}
