using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <param name="ResumeSessionId">The session to resume, or null for a new one.</param>
/// <param name="SessionId">The run's session id: the resumed one, or the id assigned to the new session.</param>
/// <param name="SettingsPath">The run's settings file with the guard hook (<see cref="GuardSettings"/>); mandatory.</param>
/// <param name="StartsTainted">The resumed session already had email: only the read-only tools are allowed.</param>
/// <remarks>No prompt: the chat text goes to Claude's standard input, never on its command line.</remarks>
internal sealed record ClaudeRunArguments(
    string? ResumeSessionId,
    string SessionId,
    string McpConfigPath,
    string SettingsPath,
    string? Model,
    bool StartsTainted);

/// <summary>
/// Builds the argument list for one headless Claude turn. The list is passed through
/// <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>, never joined into a shell string.
/// There is no way to build a run without the guard settings.
/// </summary>
internal static class ClaudeArgumentBuilder
{
    /// <summary>
    /// Claude may only auto-use the two MCP servers this agent configures. Anything else that would
    /// need approval (Bash, file writes, other tools) is denied by <c>--permission-mode dontAsk</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedTools = ["mcp__maiordomus__*", "mcp__hooks__*"];

    /// <summary>
    /// The allowlist of a run that starts tainted: only the read-only MCP tools, so <c>dontAsk</c> denies every other tool
    /// even if the guard hook were not run (a hook that cannot start or times out does not block).
    /// </summary>
    public static readonly IReadOnlyList<string> TaintedAllowedTools =
        [.. ToolGuard.ReadOnlyTools.Where(t => t.StartsWith("mcp__", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    /// <summary>
    /// The only built-in tools the run gets: loading skills and loading deferred MCP tool schemas. Verified against
    /// Claude Code 2.1: without <c>--tools</c>, a dontAsk run could still use Bash, Read, Glob, Grep and the Agent tool
    /// (some calls are auto-approved), so permission mode alone is not a sandbox.
    /// </summary>
    public const string BuiltInTools = "Skill,ToolSearch";

    /// <summary>
    /// The built-in tools of a run that starts tainted: no <c>Skill</c>. Claude Code auto-allows Skill even outside
    /// <c>--allowedTools</c> (verified), and a skill can run shell preprocessing or fork a subagent, so it must not depend
    /// on the guard hook running.
    /// </summary>
    public const string TaintedBuiltInTools = "ToolSearch";

    /// <summary>Belt and braces on top of <see cref="BuiltInTools"/>: a deny rule wins over any allow rule in user settings.</summary>
    public static readonly IReadOnlyList<string> DisallowedTools =
    [
        "Bash", "PowerShell", "Read", "Write", "Edit", "NotebookEdit", "Glob", "Grep", "WebFetch", "WebSearch",
        "Agent", "Task", "Workflow", "Monitor", "CronCreate", "RemoteTrigger", "SendMessage", "EnterWorktree",
    ];

    public static IReadOnlyList<string> Build(ClaudeRunArguments run)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(run.SettingsPath);
        // One JSON event per line while Claude works (tool uses are relayed as progress), whole messages only: no partial
        // text is ever streamed, so a reply is only relayed once it is final (and defanged when tainted).
        var args = new List<string> { "-p", "--output-format", "stream-json", "--verbose" };

        if (!string.IsNullOrWhiteSpace(run.ResumeSessionId))
        {
            args.AddRange(["--resume", run.ResumeSessionId]);
        }
        else
        {
            // Assigned up front so the hooks server knows which session to record as tainted while the run is going.
            args.AddRange(["--session-id", run.SessionId]);
        }

        // --strict-mcp-config keeps the user's other MCP servers out of a chat-driven session.
        args.AddRange(["--mcp-config", run.McpConfigPath, "--strict-mcp-config", "--permission-mode", "dontAsk"]);
        args.Add("--allowedTools");
        args.AddRange(run.StartsTainted ? TaintedAllowedTools : AllowedTools);
        args.AddRange(["--tools", run.StartsTainted ? TaintedBuiltInTools : BuiltInTools]);
        args.Add("--disallowedTools");
        args.AddRange(DisallowedTools);
        args.AddRange(["--settings", run.SettingsPath]);

        if (!string.IsNullOrWhiteSpace(run.Model))
        {
            args.AddRange(["--model", run.Model]);
        }

        // No positional prompt: claude -p reads it from standard input (verified with Claude Code 2.1 for new and resumed
        // sessions, UTF-8 and text starting with "-"). The command line of a process is readable by other local users and
        // limited to 32 767 characters on Windows; stdin is neither, and untrusted text can never be parsed as an option.
        return args;
    }
}
