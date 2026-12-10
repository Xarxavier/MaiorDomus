using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Host.Agents;

/// <summary>A frame received from an agent (see docs/ARCHITECTURE.md, "Agent WebSocket").</summary>
public abstract record AgentFrame;

/// <param name="Machine">The agent's machine name; null from agents that predate multi-machine support.</param>
/// <param name="Capabilities">The known capabilities the agent announced (<see cref="AgentProtocol.KnownCapabilities"/>); empty from older agents.</param>
public sealed record AgentHelloFrame(string? AgentVersion, string? ClaudeVersion, string? Machine = null, IReadOnlyList<string>? Capabilities = null) : AgentFrame
{
    public IReadOnlyList<string> Capabilities { get; init; } = Capabilities ?? [];
}

/// <param name="Tainted">The run had email content in its context (<c>"tainted": true</c>; absent from older agents).</param>
public sealed record AgentReplyFrame(Guid Id, string Text, string? SessionId, bool Tainted = false) : AgentFrame;

public sealed record AgentErrorFrame(Guid Id, string? Message, bool Tainted = false) : AgentFrame;

public sealed record AgentPongFrame : AgentFrame;

/// <summary>Claude started using a tool while running prompt <paramref name="Id"/>; <paramref name="Tool"/> is a checked plain name.</summary>
public sealed record AgentProgressFrame(Guid Id, string Tool) : AgentFrame;

/// <summary>The full tab list of every terminal on the agent's machine.</summary>
/// <param name="Available">False when the agent reports <c>bridges: 0</c>: no terminal is reachable any more.</param>
public sealed record AgentBridgeTabsFrame(IReadOnlyList<BridgeTab> Tabs, bool Available = true) : AgentFrame;

/// <param name="Prompt">The user message that started the turn (<c>prompt</c>, <c>promptTruncated</c>, <c>promptSource</c>,
/// <c>deliveryId</c>), checked; null when absent or not valid, and from agents or terminals that predate it.</param>
public sealed record AgentBridgeTurnFinishedFrame(string TabId, string Title, long DurationMs, string Text, BridgeTurnPrompt? Prompt = null) : AgentFrame;

public sealed record AgentBridgeNeedsYouFrame(string TabId, string Title, string Reason, IReadOnlyList<BridgeOption> Options) : AgentFrame;

/// <summary>The terminal typed text into a tab but skipped its Enter because a prompt opened (<c>bridge_send_dropped</c>).</summary>
public sealed record AgentBridgeSendDroppedFrame(string TabId, string Title, string? DeliveryId = null) : AgentFrame;

/// <param name="Error">Already reduced to a known code by <see cref="BridgeRules.ErrorCodeOf"/>; null when <paramref name="Ok"/>.</param>
/// <param name="Path">A clone's folder (<c>result.path</c>), cleaned; also sent with <c>repo_exists</c>.</param>
/// <param name="TabId">A new tab's id (<c>result.tabId</c>), when valid.</param>
/// <param name="Exists">Whether the clone folder is already taken (<c>result.exists</c>).</param>
/// <param name="Text">A tab's last assistant text (<c>result.text</c>, answer to <c>bridge_last_reply</c>), cleaned and cut.</param>
/// <param name="Update">The terminal's answer to <c>bridge_install_update</c> (<c>result.status</c> and its versions), checked.</param>
/// <param name="Target">The answer to <c>bridge_update_target</c> (<c>result.instance</c>, <c>app</c>, <c>version</c>, <c>focused</c>), checked.</param>
public sealed record AgentBridgeResultFrame(
    string Id,
    bool Ok,
    string? Error,
    string? Path = null,
    string? TabId = null,
    bool Exists = false,
    string? Text = null,
    BridgeUpdate? Update = null,
    BridgeUpdateTarget? Target = null) : AgentFrame;

/// <summary>
/// <c>bridge_terminal_update</c>: news of an update the agent asked terminal <paramref name="Instance"/> for (statuses in
/// <see cref="BridgeTerminalUpdated"/>); <paramref name="Version"/> is null unless valid.
/// </summary>
public sealed record AgentBridgeTerminalUpdateFrame(string Instance, string Status, string? Version) : AgentFrame;

/// <summary>
/// The server side of the agent protocol. Hand-written JSON, mirroring the agent's serializer, so the
/// property order and null handling stay byte-compatible and an unknown or malformed frame is dropped
/// instead of tearing the connection down. Bridge frames come from the user's machine, outside the
/// server's trust boundary: every field is checked against <see cref="BridgeRules"/> and cut to size here,
/// and the <c>machine</c> field they carry is ignored (the socket says which machine sent them).
/// </summary>
public static class AgentProtocol
{
    /// <summary>Versions are only displayed; anything longer is not a real version string.</summary>
    private const int MaxVersionLength = 64;

    /// <summary>Command ids are server-generated GUIDs; a longer echo is not one of ours.</summary>
    private const int MaxCommandIdLength = 64;

    /// <summary>The agent may cancel a prompt it runs (<c>cancel</c> frame).</summary>
    public const string CancelCapability = "cancel";

    /// <summary>The agent sends <c>progress</c> frames while it runs a prompt.</summary>
    public const string ProgressCapability = "progress";

    /// <summary>
    /// The agent puts the server's conversation context in front of a prompt that starts a new Claude session and the catch-up
    /// in front of a resumed one (<c>context</c>, <c>catchUp</c> and <c>summaryDue</c> prompt fields, agent 0.7.0).
    /// </summary>
    public const string ContextCapability = "context";

    /// <summary>
    /// The agent answers <c>bridge_update_target</c> and <c>bridge_install_update</c> (agent 0.7.0). An older agent ignores them,
    /// so the <c>terminal_update</c> tool refuses at once instead of waiting for an answer that never comes.
    /// </summary>
    public const string TerminalUpdateCapability = "terminal_update";

    /// <summary>Capabilities the server knows; anything else in <c>hello</c> is dropped (not supported).</summary>
    public static readonly IReadOnlyList<string> KnownCapabilities = [CancelCapability, ProgressCapability, ContextCapability, TerminalUpdateCapability];

    /// <summary>
    /// Upgrade header with the agent's capabilities, comma-separated, so the first prompt after a connect (sent before the
    /// agent's <c>hello</c> arrives) already uses them. <c>hello.capabilities</c> stays the record; agents before 0.7.0 send no header.
    /// </summary>
    public const string CapabilitiesHeader = "X-Maiordomus-Capabilities";

    /// <summary>Only this many <c>capabilities</c> entries are looked at; a real agent sends a handful.</summary>
    private const int MaxCapabilityEntries = 16;

    /// <summary>Tool names in <c>progress</c> frames (Claude's tool names, MCP ones included).</summary>
    public const int MaxToolNameLength = 128;

    private static readonly Regex ToolName = new(@"^[A-Za-z0-9_.:-]+\z", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        // Prompts carry arbitrary chat text; escaping non-ASCII would only bloat frames.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <param name="sessionTainted">Adds <c>"sessionTainted": true</c> (only when true, so older agents see the frame as before).</param>
    /// <param name="context">The conversation so far, for a new session; only for <c>context</c> agents (absent when null).</param>
    /// <param name="catchUp">Turns answered on other machines, for a resumed session; only for <c>context</c> agents.</param>
    /// <param name="summaryDue">Adds <c>"summaryDue": true</c> (only when true); only for <c>context</c> agents.</param>
    /// <param name="requeueOnMissingSession">
    /// Adds <c>"requeueOnMissingSession": true</c> (only when true): a <c>context</c> agent that does not find the session
    /// answers <c>msnAgentClaudeSessionNotFound</c> instead of retrying without context, and the server sends the prompt again.
    /// </param>
    public static string Prompt(Guid id, Guid conversationId, string text, string? sessionId, bool sessionTainted = false,
        string? context = null, string? catchUp = null, bool summaryDue = false, bool requeueOnMissingSession = false)
    {
        var frame = new JsonObject
        {
            ["type"] = "prompt",
            ["id"] = id.ToString(),
            ["conversationId"] = conversationId.ToString(),
            ["text"] = text,
            ["sessionId"] = sessionId,
        };
        if (sessionTainted)
        {
            frame["sessionTainted"] = true;
        }

        if (context is not null)
        {
            frame["context"] = context;
        }

        if (catchUp is not null)
        {
            frame["catchUp"] = catchUp;
        }

        if (summaryDue)
        {
            frame["summaryDue"] = true;
        }

        if (requeueOnMissingSession)
        {
            frame["requeueOnMissingSession"] = true;
        }

        return frame.ToJsonString(Options);
    }

    /// <summary>The known capabilities in a <see cref="CapabilitiesHeader"/> value, each once; empty when absent.</summary>
    public static IReadOnlyList<string> ParseCapabilitiesHeader(string? header)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(header))
        {
            return result;
        }

        foreach (var name in header.Split(',', MaxCapabilityEntries + 1, StringSplitOptions.TrimEntries).Take(MaxCapabilityEntries))
        {
            if (KnownCapabilities.Contains(name) && !result.Contains(name))
            {
                result.Add(name);
            }
        }

        return result;
    }

    public static string Reset(Guid conversationId) =>
        new JsonObject { ["type"] = "reset", ["conversationId"] = conversationId.ToString() }.ToJsonString(Options);

    /// <summary><c>cancel</c>: stop prompt <paramref name="id"/> (only sent to an agent that announced the <c>cancel</c> capability).</summary>
    public static string Cancel(Guid id) =>
        new JsonObject { ["type"] = "cancel", ["id"] = id.ToString() }.ToJsonString(Options);

    public static string Ping() => new JsonObject { ["type"] = "ping" }.ToJsonString(Options);

    /// <summary><c>work_enabled</c> / <c>work_disabled</c>: whether the agent may run its terminal bridges. Sent on every connect and on change.</summary>
    public static string WorkState(bool enabled) =>
        new JsonObject { ["type"] = enabled ? "work_enabled" : "work_disabled" }.ToJsonString(Options);

    /// <summary><c>sleep</c>: the user put the assistant to sleep; the agent stops everything, disconnects and only polls its state.</summary>
    public static string Sleep() => new JsonObject { ["type"] = "sleep" }.ToJsonString(Options);

    /// <summary>A terminal command for the agent; the caller has validated it with <see cref="BridgeRules.IsValid"/>.</summary>
    public static string Bridge(string id, BridgeCommand command)
    {
        switch (command.Kind)
        {
            case BridgeCommandKind.OpenTab:
                var open = new JsonObject { ["type"] = "bridge_open_tab", ["id"] = id, ["cwd"] = command.Cwd };
                if (command.Title is not null)
                {
                    open["title"] = command.Title;
                }

                open["claude"] = true;
                if (command.Text is not null)
                {
                    open["prompt"] = command.Text;
                }

                return open.ToJsonString(Options);
            case BridgeCommandKind.InstallUpdate:
                return new JsonObject { ["type"] = "bridge_install_update", ["id"] = id, ["instance"] = command.Instance }.ToJsonString(Options);
            case BridgeCommandKind.UpdateTarget:
                return new JsonObject { ["type"] = "bridge_update_target", ["id"] = id }.ToJsonString(Options);
            case BridgeCommandKind.ResolveClone or BridgeCommandKind.Clone:
                return new JsonObject
                {
                    ["type"] = command.Kind == BridgeCommandKind.Clone ? "workspace_clone" : "workspace_resolve",
                    ["id"] = id,
                    ["url"] = command.Url,
                }.ToJsonString(Options);
        }

        var node = new JsonObject
        {
            ["type"] = command.Kind switch
            {
                BridgeCommandKind.SendText => "bridge_send_text",
                BridgeCommandKind.Clear => "bridge_clear",
                BridgeCommandKind.Answer => "bridge_answer",
                BridgeCommandKind.Focus => "bridge_focus",
                BridgeCommandKind.LastReply => "bridge_last_reply",
                _ => throw new ArgumentOutOfRangeException(nameof(command)),
            },
            ["id"] = id,
            ["tabId"] = command.TabId,
        };
        if (command.Kind == BridgeCommandKind.SendText)
        {
            node["text"] = command.Text;
            if (command.DeliveryId is not null)
            {
                node["deliveryId"] = command.DeliveryId;
            }
        }
        else if (command.Kind == BridgeCommandKind.Answer)
        {
            node["choice"] = command.Choice;
        }

        return node.ToJsonString(Options);
    }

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
            "hello" => new AgentHelloFrame(
                Truncate(ReadString(root, "agentVersion")),
                Truncate(ReadString(root, "claudeVersion")),
                ReadString(root, "machine") is { } machine && BridgeRules.IsValidMachineName(machine) ? machine : null,
                ReadCapabilities(root)),
            "reply" => Guid.TryParse(ReadString(root, "id"), out var replyId) && ReadString(root, "text") is { } text
                ? new AgentReplyFrame(replyId, text, ReadString(root, "sessionId"), IsTrue(root, "tainted"))
                : null,
            "error" => Guid.TryParse(ReadString(root, "id"), out var errorId)
                ? new AgentErrorFrame(errorId, ReadString(root, "message"), IsTrue(root, "tainted"))
                : null,
            "pong" => new AgentPongFrame(),
            "progress" => Guid.TryParse(ReadString(root, "id"), out var progressId) && ReadString(root, "tool") is { } tool && IsToolName(tool)
                ? new AgentProgressFrame(progressId, tool)
                : null,
            "bridge_tabs" => root["tabs"] is JsonArray tabs
                ? new AgentBridgeTabsFrame(ReadTabs(tabs), !(root["bridges"] is JsonValue bridges && bridges.TryGetValue<int>(out var count) && count <= 0))
                : null,
            "bridge_turn_finished" => ReadTurnFinished(root),
            "bridge_needs_you" => ReadNeedsYou(root),
            "bridge_send_dropped" => ReadString(root, "tabId") is { } droppedTab && BridgeRules.IsValidTabId(droppedTab)
                ? new AgentBridgeSendDroppedFrame(
                    droppedTab,
                    BridgeRules.Clean(ReadString(root, "title"), BridgeRules.MaxTitleLength),
                    ReadString(root, "deliveryId") is { } deliveryId && BridgeRules.IsValidTabId(deliveryId) ? deliveryId : null)
                : null,
            "bridge_result" => ReadResult(root),
            "bridge_terminal_update" => ReadString(root, "status") is { } updateStatus && BridgeTerminalUpdated.IsKnownStatus(updateStatus)
                && ReadString(root, "instance") is { } instance && BridgeRules.IsValidInstance(instance)
                ? new AgentBridgeTerminalUpdateFrame(instance, updateStatus, BridgeRules.VersionOrNull(ReadString(root, "version")))
                : null,
            _ => null,
        };
    }

    /// <summary>The known capabilities among the first <see cref="MaxCapabilityEntries"/> entries, each once; empty when absent.</summary>
    private static List<string> ReadCapabilities(JsonObject root)
    {
        var result = new List<string>();
        if (root["capabilities"] is not JsonArray items)
        {
            return result;
        }

        foreach (var item in items.Take(MaxCapabilityEntries))
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var name) && KnownCapabilities.Contains(name) && !result.Contains(name))
            {
                result.Add(name);
            }
        }

        return result;
    }

    private static bool IsToolName(string tool) => tool.Length <= MaxToolNameLength && ToolName.IsMatch(tool);

    private static bool IsTrue(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static List<BridgeTab> ReadTabs(JsonArray tabs)
    {
        var result = new List<BridgeTab>();
        foreach (var item in tabs)
        {
            if (result.Count == BridgeRules.MaxTabs)
            {
                break;
            }

            if (item is not JsonObject tab || ReadString(tab, "tabId") is not { } tabId || !BridgeRules.IsValidTabId(tabId)
                || result.Any(t => t.TabId == tabId))
            {
                continue;
            }

            var claude = tab["claude"] as JsonObject;
            var state = (claude is null ? null : ReadString(claude, "state")) switch
            {
                "idle" => BridgeTabState.Idle,
                "working" => BridgeTabState.Working,
                "waiting" => BridgeTabState.Waiting,
                _ => BridgeTabState.None,
            };
            var reason = claude is null ? null : BridgeRules.Clean(ReadString(claude, "reason"), BridgeRules.MaxReasonLength);
            var cwd = BridgeRules.Clean(ReadString(tab, "cwd"), BridgeRules.MaxPathLength);
            var project = ReadString(tab, "project");
            result.Add(new BridgeTab(
                tabId,
                BridgeRules.Clean(ReadString(tab, "title"), BridgeRules.MaxTitleLength),
                state,
                ReadBool(tab, "focused"),
                ReadBool(tab, "remote"),
                string.IsNullOrEmpty(reason) ? null : reason,
                cwd.Length == 0 ? null : cwd,
                BridgeRules.IsValidProject(project) ? project : null,
                ReadBool(tab, "deliveryIds")));
        }

        return result;
    }

    private static AgentBridgeTurnFinishedFrame? ReadTurnFinished(JsonObject root)
    {
        if (ReadString(root, "tabId") is not { } tabId || !BridgeRules.IsValidTabId(tabId))
        {
            return null;
        }

        var duration = root["durationMs"] is JsonValue value && value.TryGetValue<long>(out var ms) && ms >= 0 ? ms : 0;
        return new AgentBridgeTurnFinishedFrame(
            tabId,
            BridgeRules.Clean(ReadString(root, "title"), BridgeRules.MaxTitleLength),
            duration,
            BridgeRules.Clean(ReadString(root, "text"), BridgeRules.MaxTextLength, singleLine: false),
            ReadTurnPrompt(root));
    }

    /// <summary>
    /// The prompt of a finished turn, or null when there is none worth showing: missing, over
    /// <see cref="BridgeRules.MaxPromptLength"/>, blank once cleaned, or of an unknown source.
    /// </summary>
    private static BridgeTurnPrompt? ReadTurnPrompt(JsonObject root)
    {
        var source = ReadString(root, "promptSource");
        if (!BridgeTurnPrompt.IsKnownSource(source) || BridgeRules.CleanPrompt(ReadString(root, "prompt")) is not { } prompt)
        {
            return null;
        }

        var deliveryId = ReadString(root, "deliveryId");
        return new BridgeTurnPrompt(prompt, IsTrue(root, "promptTruncated"), source!, BridgeRules.IsValidTabId(deliveryId) ? deliveryId : null);
    }

    private static AgentBridgeNeedsYouFrame? ReadNeedsYou(JsonObject root)
    {
        if (ReadString(root, "tabId") is not { } tabId || !BridgeRules.IsValidTabId(tabId))
        {
            return null;
        }

        var options = new List<BridgeOption>();
        if (root["options"] is JsonArray items)
        {
            foreach (var item in items)
            {
                if (options.Count == BridgeRules.MaxOptions)
                {
                    break;
                }

                if (item is JsonObject option && ReadString(option, "choice") is { } choice && BridgeRules.IsValidChoice(choice)
                    && options.All(o => o.Choice != choice))
                {
                    var label = BridgeRules.Clean(ReadString(option, "label"), BridgeRules.MaxLabelLength);
                    options.Add(new BridgeOption(choice, label.Length == 0 ? choice : label));
                }
            }
        }

        return new AgentBridgeNeedsYouFrame(
            tabId,
            BridgeRules.Clean(ReadString(root, "title"), BridgeRules.MaxTitleLength),
            BridgeRules.Clean(ReadString(root, "reason"), BridgeRules.MaxReasonLength),
            options);
    }

    private static AgentBridgeResultFrame? ReadResult(JsonObject root)
    {
        if (ReadString(root, "id") is not { Length: > 0 and <= MaxCommandIdLength } id)
        {
            return null;
        }

        var ok = ReadBool(root, "ok");
        var result = root["result"] as JsonObject;
        var path = result is null ? string.Empty : BridgeRules.Clean(ReadString(result, "path"), BridgeRules.MaxPathLength);
        var tabId = result is null ? null : ReadString(result, "tabId");
        var text = result is null ? string.Empty : BridgeRules.Clean(ReadString(result, "text"), BridgeRules.MaxTextLength, singleLine: false);
        return new AgentBridgeResultFrame(
            id,
            ok,
            ok ? null : BridgeRules.ErrorCodeOf(ReadString(root, "error")),
            path.Length == 0 ? null : path,
            BridgeRules.IsValidTabId(tabId) ? tabId : null,
            result is not null && ReadBool(result, "exists"),
            text.Length == 0 ? null : text,
            ok && result is not null ? ReadUpdate(result) : null,
            ok && result is not null ? ReadTarget(result) : null);
    }

    /// <summary>A <c>bridge_update_target</c> answer: a valid instance, else null; an app name that is not valid is shown generically.</summary>
    private static BridgeUpdateTarget? ReadTarget(JsonObject result) =>
        ReadString(result, "instance") is { } instance && BridgeRules.IsValidInstance(instance)
            ? new BridgeUpdateTarget(
                instance,
                ReadString(result, "app") is { } app && BridgeRules.IsValidApp(app) ? app : BridgeRules.DefaultApp,
                BridgeRules.VersionOrNull(ReadString(result, "version")),
                ReadBool(result, "focused"))
            : null;

    /// <summary>
    /// An <c>install_update</c> answer: a known status with its checked versions, else null. Only <c>restart: "auto"</c>
    /// means the terminal restarts by itself; anything else is taken as waiting for the user, so no false alarm is raised.
    /// </summary>
    private static BridgeUpdate? ReadUpdate(JsonObject result)
    {
        var status = ReadString(result, "status");
        if (!BridgeUpdate.IsKnownStatus(status))
        {
            return null;
        }

        return new BridgeUpdate(
            status!,
            BridgeRules.VersionOrNull(ReadString(result, "from")),
            BridgeRules.VersionOrNull(ReadString(result, "to")),
            BridgeRules.VersionOrNull(ReadString(result, "version")),
            status == BridgeUpdate.Installing && ReadString(result, "restart") == "auto");
    }

    private static string? Truncate(string? value) =>
        value is { Length: > MaxVersionLength } ? value[..MaxVersionLength] : value;

    private static bool ReadBool(JsonObject root, string name) =>
        root.TryGetPropertyValue(name, out var value) && value is JsonValue jsonValue && jsonValue.TryGetValue<bool>(out var flag) && flag;

    private static string? ReadString(JsonObject root, string name) =>
        root.TryGetPropertyValue(name, out var value)
        && value is JsonValue jsonValue
        && jsonValue.TryGetValue<string>(out var text)
            ? text
            : null;
}
