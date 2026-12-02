using System.Text.Json.Nodes;
using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>How Claude should launch this same executable as the local <c>hooks</c> stdio MCP server.</summary>
internal sealed record HooksServerCommand(string Command, IReadOnlyList<string> Args)
{
    /// <summary>The same launch with another subcommand in place of the trailing <c>mcp-hooks</c>.</summary>
    public HooksServerCommand WithSubcommand(string subcommand) => this with { Args = [.. Args.Take(Args.Count - 1), subcommand] };

    public static HooksServerCommand ForCurrentProcess() =>
        ForCurrentProcess(Environment.ProcessPath ?? "maiordomus-agent", typeof(HooksServerCommand).Assembly.Location);

    /// <summary>
    /// When started as <c>dotnet maiordomus-agent.dll</c>, the process path is the dotnet host, so the
    /// assembly must be passed again; a native apphost launch only needs the subcommand.
    /// </summary>
    public static HooksServerCommand ForCurrentProcess(string processPath, string assemblyPath)
    {
        var name = Path.GetFileNameWithoutExtension(processPath);
        return string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)
            ? new HooksServerCommand(processPath, [assemblyPath, "mcp-hooks"])
            : new HooksServerCommand(processPath, ["mcp-hooks"]);
    }
}

/// <summary>Generates the per-run <c>--mcp-config</c> JSON for Claude Code.</summary>
internal static class McpConfigBuilder
{
    /// <param name="runStateDirectory">The run's taint state (<see cref="Guard.RunTaint"/>), shared with the guard hook.</param>
    /// <summary>
    /// Both servers are this executable over stdio: <c>maiordomus</c> is <c>mcp-remote</c>, the guarded proxy of the server's
    /// tools (it reads the token from the agent config itself, so the token is not in this file any more), and <c>hooks</c>
    /// is <c>mcp-hooks</c>. Both get the agent's config directory and the run's taint state.
    /// </summary>
    /// <param name="sessionId">The run's Claude session, recorded as tainted by the hooks server when mail enters it.</param>
    public static string Build(HooksServerCommand agent, string configDirectory, string? runStateDirectory = null, string? sessionId = null)
    {
        var root = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [Shared.ReadOnlyMcpTools.ServerKey] = Server(agent.WithSubcommand("mcp-remote"), configDirectory, runStateDirectory, sessionId),
                // The hooks server must read the same hooks.json as this agent, whatever environment Claude gives its children.
                ["hooks"] = Server(agent, configDirectory, runStateDirectory, sessionId),
            },
        };

        return root.ToJsonString();
    }

    private static JsonObject Server(HooksServerCommand command, string configDirectory, string? runStateDirectory, string? sessionId)
    {
        var args = new JsonArray();
        foreach (var arg in command.Args)
        {
            args.Add(arg);
        }

        return new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = command.Command,
            ["args"] = args,
            ["env"] = Environment(configDirectory, runStateDirectory, sessionId),
        };
    }

    private static JsonObject Environment(string configDirectory, string? runStateDirectory, string? sessionId)
    {
        var env = new JsonObject { [AgentConfigStore.DirectoryVariable] = configDirectory };
        if (runStateDirectory is not null)
        {
            // The hooks server records here, before returning mail content, that the run is tainted.
            env[Guard.RunTaint.EnvironmentVariable] = runStateDirectory;
        }

        if (sessionId is not null)
        {
            env[Guard.RunTaint.SessionVariable] = sessionId;
        }

        return env;
    }
}
