namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>
/// Builds the argument list for one headless Claude turn. The list is passed through
/// <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>, never joined into a shell string.
/// </summary>
internal static class ClaudeArgumentBuilder
{
    /// <summary>
    /// Claude may only auto-use the two MCP servers this agent configures. Anything else that would
    /// need approval (Bash, file writes, other tools) is denied by <c>--permission-mode dontAsk</c>.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedTools = ["mcp__maiordomus__*", "mcp__hooks__*"];

    public static IReadOnlyList<string> Build(string prompt, string? resumeSessionId, string mcpConfigPath, string? model)
    {
        var args = new List<string> { "-p", "--output-format", "json" };

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            args.AddRange(["--resume", resumeSessionId]);
        }

        // --strict-mcp-config keeps the user's other MCP servers out of a chat-driven session.
        args.AddRange(["--mcp-config", mcpConfigPath, "--strict-mcp-config", "--permission-mode", "dontAsk"]);
        args.Add("--allowedTools");
        args.AddRange(AllowedTools);

        if (!string.IsNullOrWhiteSpace(model))
        {
            args.AddRange(["--model", model]);
        }

        // --mcp-config and --allowedTools are variadic, and chat text is untrusted: "--" ends option
        // parsing so the prompt is always one positional argument, even if it starts with "-".
        args.Add("--");
        args.Add(prompt);
        return args;
    }
}
