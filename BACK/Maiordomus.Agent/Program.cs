using System.Runtime.InteropServices;
using Maiordomus.Agent;
using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Hooks;

// Not disposed on purpose: signal handlers can still fire while the process is exiting.
var shutdown = new CancellationTokenSource();

void OnSignal(PosixSignalContext context)
{
    // First Ctrl+C / SIGTERM stops gracefully (closes the socket, kills a running Claude);
    // a second one falls through to the default handler and exits immediately.
    if (!shutdown.IsCancellationRequested)
    {
        context.Cancel = true;
        shutdown.Cancel();
    }
}

using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);

var store = AgentConfigStore.ForCurrentUser();
try
{
    return args switch
    {
        ["run"] => await RunCommand.RunAsync(store, shutdown.Token),
        ["config", .. var rest] => ConfigCommand.Run(rest, store),
        ["mcp-hooks"] => await RunHooksServerAsync(store, shutdown.Token),
        ["doctor"] => await DoctorCommand.RunAsync(store, shutdown.Token),
        ["notify", var text] => await NotifyCommand.RunAsync(text, store, shutdown.Token),
        ["--version"] => PrintVersion(),
        _ => PrintUsage(),
    };
}
catch (AgentConfigException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    return 0;
}

static async Task<int> RunHooksServerAsync(AgentConfigStore store, CancellationToken ct)
{
    IReadOnlyList<HookDefinition> hooks;
    try
    {
        hooks = HooksFile.Load(store.HooksPath);
    }
    catch (HooksFileException ex)
    {
        // Fail closed: an invalid hooks.json exposes nothing rather than a partial set.
        Console.Error.WriteLine(ex.Message);
        return 1;
    }

    await HooksMcpServer.RunAsync(new HooksToolCatalog(hooks, new ProcessHookExecutor()), ct);
    return 0;
}

static int PrintVersion()
{
    Console.WriteLine(AgentInfo.Version);
    return 0;
}

static int PrintUsage()
{
    Console.Error.WriteLine("""
        Usage: maiordomus-agent <command>

          run                         Connect to the server and serve prompts.
          config path                 Print the config file path.
          config show                 Print the configuration (token masked).
          config set <key> <value>    Set serverUrl, token, claudePath, workingDirectory, model or agentName.
          notify "<text>"             Send a short text (at most 1000 characters) to your chat.
          doctor                      Check configuration, Claude Code and server reachability.
          mcp-hooks                   Stdio MCP server for local hooks (started by Claude Code).
        """);
    return 2;
}
