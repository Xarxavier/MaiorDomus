using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Guard;
using Maiordomus.Agent.Infrastructure.Mail;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Maiordomus.Agent.Infrastructure.Hooks;

/// <summary>What a local stdio MCP server of the agent serves: a tool list and calls.</summary>
internal interface IToolProvider
{
    ValueTask<IReadOnlyList<Tool>> ListToolsAsync(CancellationToken ct);

    Task<CallToolResult> CallAsync(CallToolRequestParams call, CancellationToken ct);
}

/// <summary>
/// The agent's stdio MCP servers (official C# SDK), launched by Claude: <c>mcp-hooks</c> (the user's hooks plus the built-in
/// read-only mail tools, server key <c>hooks</c>) and <c>mcp-remote</c> (the guarded proxy of the server's tools, server key
/// <c>maiordomus</c>). Mail tool names start with the reserved <c>mail_</c> prefix, which no hook may use.
/// </summary>
internal static class HooksMcpServer
{
    public static Task RunAsync(IToolProvider tools, string serverName, CancellationToken ct) =>
        RunAsync(tools, new StdioServerTransport(serverName), ct, serverName);

    /// <summary>Serves <paramref name="tools"/> on any transport; tests use in-memory streams.</summary>
    public static async Task RunAsync(IToolProvider tools, ITransport transport, CancellationToken ct, string serverName = "maiordomus-hooks")
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = serverName, Version = AgentInfo.Version },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = async (_, token) => new ListToolsResult { Tools = [.. await tools.ListToolsAsync(token)] },
                CallToolHandler = async (request, token) =>
                    await tools.CallAsync(request.Params ?? throw new InvalidOperationException("Missing call parameters."), token),
            },
        };

        await using var server = McpServer.Create(transport, options);
        await server.RunAsync(ct);
    }
}

/// <summary>
/// Dispatches tool calls of one <c>mcp-hooks</c> process (one assistant message) to the mail tools or the user's hooks,
/// and enforces the mail barrier inside this server. Mail tools only work inside a guarded agent run
/// (<paramref name="taint"/> is null otherwise, and they refuse), and only release mail-derived text once the guard hook has
/// demonstrably run in this run (its heartbeat file). Before such a tool runs, the run and its session are recorded as
/// tainted (durably; if that fails the tool does not run), and from then on user hooks refuse to execute.
/// </summary>
internal sealed class LocalToolRouter(HooksToolCatalog hooks, MailToolCatalog mail, TaintRecorder? taint) : IToolProvider
{
    public const string MailOutsideRunMessage =
        "The mail tools only work inside the Maiordomus assistant (a run started by maiordomus-agent), where the "
        + "prompt-injection guard is active.";

    public const string HooksDisabledMessage =
        "Local hooks are disabled because email content was read in this conversation. "
        + "To run a hook, start a new conversation and ask again in your own words.";

    public const string TaintUnrecordedMessage =
        "The mail tools are unavailable: this run's safety state could not be recorded, so no email content is returned.";

    public const string GuardNotRunMessage =
        "The mail tools are unavailable: the prompt-injection guard did not run in this session, so no email content is returned.";

    private volatile bool _mailContentRead;

    public bool MailContentRead => _mailContentRead;

    public IReadOnlyList<Tool> ListTools() => [.. mail.ListTools(), .. hooks.ListTools()];

    public ValueTask<IReadOnlyList<Tool>> ListToolsAsync(CancellationToken ct) => ValueTask.FromResult(ListTools());

    public Task<CallToolResult> CallAsync(CallToolRequestParams call, CancellationToken ct) => CallAsync(call.Name, call.Arguments, ct);

    public async Task<CallToolResult> CallAsync(string name, IEnumerable<KeyValuePair<string, JsonElement>>? arguments, CancellationToken ct)
    {
        if (MailToolCatalog.IsMailTool(name))
        {
            if (taint is null)
            {
                return Error(MailOutsideRunMessage);
            }

            if (MailToolCatalog.TaintsRun(name))
            {
                // Claude runs the PreToolUse guard before every call, this one included: no heartbeat means it did not run.
                if (!taint.Run.GuardHasRun())
                {
                    return Error(GuardNotRunMessage);
                }

                // Before the call, so both records are on disk before any content can reach Claude.
                _mailContentRead = true;
                try
                {
                    taint.Record($"{name} returned email content");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return Error(TaintUnrecordedMessage);
                }
            }

            return await mail.CallAsync(name, arguments, ct);
        }

        if (_mailContentRead || (taint is not null && taint.State() != TaintState.Clean))
        {
            return Error(HooksDisabledMessage);
        }

        return await hooks.CallAsync(name, arguments, ct);
    }

    private static CallToolResult Error(string message) => new() { Content = [new TextContentBlock { Text = message }], IsError = true };
}
