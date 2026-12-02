using System.Text.Json;
using Maiordomus.Shared;

namespace Maiordomus.Agent.Infrastructure.Guard;

/// <summary>
/// What the guard answers for one tool call. A future "ask the user in chat first" policy would add a third verdict here
/// (e.g. Confirm) and a branch in <see cref="ToolGuard.DecideTool"/>. The local proxy of the server's tools is where such a
/// verdict would be enforced (it can wait for the answer before forwarding); the hook only maps verdicts to exit codes.
/// </summary>
internal enum GuardVerdict
{
    Allow,
    Deny,
}

internal sealed record GuardDecision(GuardVerdict Verdict, string? Reason)
{
    public static readonly GuardDecision Allow = new(GuardVerdict.Allow, null);

    public bool Allowed => Verdict == GuardVerdict.Allow;

    public static GuardDecision Deny(string reason) => new(GuardVerdict.Deny, reason);
}

/// <summary>
/// The decision behind <c>maiordomus-agent guard</c>, the PreToolUse hook of every headless run. Two separate questions:
/// which tools are pure reads (<see cref="IsReadOnly"/>, a fixed list), and what a tainted run may do (the policy in
/// <see cref="Decide"/>: today, only pure reads; everything else denied, including tools added in the future). Before mail
/// content enters a run everything is allowed (Claude's own permission rules still apply). Unparseable input or an
/// unreadable taint state denies (fail closed).
/// </summary>
internal static class ToolGuard
{
    /// <summary>
    /// The mail tools and the server's pure read tools: they cannot change data, send anything or act on a machine.
    /// <c>Skill</c> is deliberately absent: a skill can run shell preprocessing, declare its own allowed tools or fork a
    /// subagent, none of which this hook sees. <c>ToolSearch</c> only loads tool schemas.
    /// </summary>
    public static readonly IReadOnlySet<string> ReadOnlyTools = new HashSet<string>(
        [
            "ToolSearch",
            "mcp__hooks__mail_accounts",
            "mcp__hooks__mail_folders",
            "mcp__hooks__mail_search",
            "mcp__hooks__mail_read",
            .. ReadOnlyMcpTools.Names.Select(RemoteToolName),
        ],
        StringComparer.Ordinal);

    /// <summary>The name Claude sees for a tool of the server (<c>mcp__maiordomus__&lt;name&gt;</c>).</summary>
    public static string RemoteToolName(string name) => $"mcp__{ReadOnlyMcpTools.ServerKey}__{name}";

    public const string TaintedReason =
        "Blocked by Maiordomus: email content was read in this conversation, so only read-only tools may run. "
        + "Do not retry or work around this. Tell the user what you found and that, to act on it, they should start a new "
        + "conversation with /new and ask again in their own words.";

    /// <summary>Upper bound of the hook input read from stdin; a real one is a few kilobytes.</summary>
    public const int MaxInputChars = 1024 * 1024;

    public static bool IsReadOnly(string tool) => ReadOnlyTools.Contains(tool);

    public static GuardDecision Decide(string? hookInput, TaintState state)
    {
        if (ToolName(hookInput) is not { } tool)
        {
            return GuardDecision.Deny("Blocked by Maiordomus: the tool call could not be checked (unreadable hook input).");
        }

        // The hook is stricter than the proxy when the state is unreadable: it cannot tell what else may be broken.
        return state == TaintState.Unknown
            ? GuardDecision.Deny("Blocked by Maiordomus: the safety state of this run cannot be read, so no tool may run.")
            : DecideTool(tool, state);
    }

    /// <summary>
    /// The policy for one tool, by the name Claude sees: everything in a clean run; in a tainted run, or when the state
    /// cannot be read (fail closed), only the read-only tools.
    /// </summary>
    public static GuardDecision DecideTool(string tool, TaintState state) =>
        state == TaintState.Clean ? GuardDecision.Allow : TaintedPolicy(tool);

    /// <summary>The policy for a tainted run. Changing "deny" into "ask the user" would happen here only.</summary>
    private static GuardDecision TaintedPolicy(string tool) =>
        IsReadOnly(tool) ? GuardDecision.Allow : GuardDecision.Deny(TaintedReason);

    /// <summary>The <c>tool_name</c> of a PreToolUse hook input, or null when the input is not that.</summary>
    public static string? ToolName(string? hookInput)
    {
        if (string.IsNullOrEmpty(hookInput) || hookInput.Length > MaxInputChars)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(hookInput);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("tool_name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 } value
                    ? value
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
