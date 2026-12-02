using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Cli;

/// <summary>
/// <c>maiordomus-agent guard [--state &lt;run dir&gt;]</c> (internal): the PreToolUse hook Claude runs before every tool
/// call of a headless run. Without <c>--state</c> the run directory comes from <see cref="RunTaint.EnvironmentVariable"/>,
/// which is how the hook is configured, so no path appears in its command line. Reads the hook input from stdin, decides with <see cref="ToolGuard"/>, and answers the way
/// Claude Code blocks a call: exit code 2 with the reason on stderr (verified against Claude Code 2.1 in -p mode with
/// dontAsk, for MCP tools). Exit 0 lets Claude's normal permission rules decide. Anything unexpected blocks.
/// </summary>
internal static class GuardCommand
{
    public const int Block = 2;

    public static int Run(string[] args, TextReader input, TextWriter error) =>
        Run(args, input, error, Environment.GetEnvironmentVariable);

    public static int Run(string[] args, TextReader input, TextWriter error, Func<string, string?> getEnvironmentVariable)
    {
        try
        {
            var state = args switch
            {
                ["--state", { Length: > 0 } path] => path,
                [] => getEnvironmentVariable(RunTaint.EnvironmentVariable),
                _ => null,
            };
            if (string.IsNullOrEmpty(state))
            {
                error.WriteLine("Blocked by Maiordomus: the guard was started without its run state.");
                return Block;
            }

            var run = new RunTaint(state);
            // Before answering: the mail tools release content only once this file exists in the run.
            run.WriteHeartbeat();
            var hookInput = ReadBounded(input);
            var decision = ToolGuard.Decide(hookInput, run.Read());
            if (decision.Allowed)
            {
                return 0;
            }

            error.WriteLine(decision.Reason);
            return Block;
        }
        catch (Exception)
        {
            // Fail closed whatever went wrong; no detail, it would only reach Claude.
            error.WriteLine("Blocked by Maiordomus: the tool call could not be checked.");
            return Block;
        }
    }

    /// <summary>The input, or null when it is longer than <see cref="ToolGuard.MaxInputChars"/> (then it is not checked: blocked).</summary>
    private static string? ReadBounded(TextReader input)
    {
        var buffer = new char[ToolGuard.MaxInputChars + 1];
        var total = 0;
        int read;
        while (total < buffer.Length && (read = input.Read(buffer, total, buffer.Length - total)) > 0)
        {
            total += read;
        }

        return total > ToolGuard.MaxInputChars ? null : new string(buffer, 0, total);
    }
}
