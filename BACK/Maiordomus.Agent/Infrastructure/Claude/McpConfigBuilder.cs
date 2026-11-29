using System.Text.Json.Nodes;
using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>How Claude should launch this same executable as the local <c>hooks</c> stdio MCP server.</summary>
internal sealed record HooksServerCommand(string Command, IReadOnlyList<string> Args)
{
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
    public static string Build(Uri mcpUri, string token, HooksServerCommand hooks, string configDirectory)
    {
        var hooksArgs = new JsonArray();
        foreach (var arg in hooks.Args)
        {
            hooksArgs.Add(arg);
        }

        var root = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["maiordomus"] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = mcpUri.ToString(),
                    ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" },
                },
                ["hooks"] = new JsonObject
                {
                    ["type"] = "stdio",
                    ["command"] = hooks.Command,
                    ["args"] = hooksArgs,
                    // The hooks server must read the same hooks.json as this agent, whatever
                    // environment Claude gives its child processes.
                    ["env"] = new JsonObject { [AgentConfigStore.DirectoryVariable] = configDirectory },
                },
            },
        };

        return root.ToJsonString();
    }
}
