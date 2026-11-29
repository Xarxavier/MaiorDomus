using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Maiordomus.Agent.Infrastructure.Hooks;

/// <summary>Stdio MCP server (official C# SDK) that Claude launches as the <c>hooks</c> server.</summary>
internal static class HooksMcpServer
{
    public static async Task RunAsync(HooksToolCatalog catalog, CancellationToken ct)
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "maiordomus-hooks", Version = AgentInfo.Version },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. catalog.ListTools()] }),
                CallToolHandler = async (request, token) =>
                {
                    var call = request.Params ?? throw new InvalidOperationException("Missing call parameters.");
                    return await catalog.CallAsync(call.Name, call.Arguments, token);
                },
            },
        };

        await using var server = McpServer.Create(new StdioServerTransport("maiordomus-hooks"), options);
        await server.RunAsync(ct);
    }
}
