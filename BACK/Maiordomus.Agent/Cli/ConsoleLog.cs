namespace Maiordomus.Agent.Cli;

/// <summary>
/// Log lines go to stderr: stdout is reserved for command output and, in <c>mcp-hooks</c> mode,
/// for the MCP protocol itself.
/// </summary>
internal static class ConsoleLog
{
    public static void Write(string message) =>
        Console.Error.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {message}");
}
