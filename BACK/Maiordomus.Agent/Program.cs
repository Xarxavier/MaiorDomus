using System.Runtime.InteropServices;
using Maiordomus.Agent;
using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Guard;
using Maiordomus.Agent.Infrastructure.Hooks;
using Maiordomus.Agent.Infrastructure.Mail;
using Maiordomus.Agent.Infrastructure.Vault;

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
        ["config", "show"] => await WithUpdateNoticeAsync(ConfigCommand.Run(["show"], store)),
        ["config", .. var rest] => ConfigCommand.Run(rest, store),
        ["mcp-hooks"] => await RunHooksServerAsync(store, shutdown.Token),
        // Internal: the guarded local proxy of the server's MCP tools, started by Claude for headless runs.
        ["mcp-remote"] => await RunRemoteProxyAsync(store, shutdown.Token),
        // Internal: the PreToolUse hook of headless runs (exit 2 blocks the tool). Not in the usage text.
        ["guard", .. var rest] => GuardCommand.Run(rest, Console.In, Console.Error),
        ["doctor"] => await DoctorCommand.RunAsync(store, shutdown.Token),
        ["notify", var text] => await NotifyCommand.RunAsync(text, store, shutdown.Token),
        ["update", .. var rest] => await UpdateCommand.RunAsync(rest, store, shutdown.Token),
        ["vault", .. var rest] => await VaultCommand.RunAsync(rest, store, shutdown.Token),
        ["mail", .. var rest] => await MailCommand.RunAsync(rest, store, shutdown.Token),
        ["--version"] or ["version"] => await WithUpdateNoticeAsync(PrintVersion()),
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
        var loaded = HooksFile.LoadWithWarnings(store.HooksPath);
        foreach (var warning in loaded.Warnings)
        {
            // stderr: stdout carries the MCP protocol.
            Console.Error.WriteLine(warning);
        }

        hooks = loaded.Hooks;
    }
    catch (HooksFileException ex)
    {
        // Fail closed: an invalid hooks.json exposes nothing rather than a partial set.
        Console.Error.WriteLine(ex.Message);
        return 1;
    }

    // The vault is read (and decrypted with this machine's cached key) on the first mail tool call, not at start-up:
    // a Claude run that never touches mail makes no extra request.
    using var http = HttpVaultRemote.CreateHttpClient();
    var mail = new MailToolCatalog(token => LoadVaultAsync(store, http, token), new ImapMailConnector());
    var taint = TaintRecorder.FromEnvironment(Environment.GetEnvironmentVariable, TaintedSessions.For(store));
    await HooksMcpServer.RunAsync(new LocalToolRouter(new HooksToolCatalog(hooks, new ProcessHookExecutor()), mail, taint), "maiordomus-hooks", ct);
    return 0;
}

static async Task<int> RunRemoteProxyAsync(AgentConfigStore store, CancellationToken ct)
{
    var config = store.Load();
    if (config.ServerUrl is null || config.Token is null || Maiordomus.Agent.Infrastructure.Connection.AgentEndpoints.ServerUrlProblem(config.ServerUrl) is not null)
    {
        Console.Error.WriteLine("Config incomplete (serverUrl, token): the server's tools are unavailable.");
        return 2;
    }

    await using var remote = new Maiordomus.Agent.Infrastructure.Remote.McpRemoteTools(
        Maiordomus.Agent.Infrastructure.Connection.AgentEndpoints.Mcp(config.ServerUrl), config.Token);
    var proxy = new Maiordomus.Agent.Infrastructure.Remote.RemoteToolProxy(remote, RunTaint.FromEnvironment(Environment.GetEnvironmentVariable));
    await HooksMcpServer.RunAsync(proxy, "maiordomus-remote", ct);
    return 0;
}

static Task<VaultDocument> LoadVaultAsync(AgentConfigStore store, HttpClient http, CancellationToken ct)
{
    var config = store.Load();
    if (config.ServerUrl is null || config.Token is null || Maiordomus.Agent.Infrastructure.Connection.AgentEndpoints.ServerUrlProblem(config.ServerUrl) is not null)
    {
        throw new VaultException("The agent configuration is incomplete (serverUrl, token); the mail tools cannot reach the vault.");
    }

    var remote = new HttpVaultRemote(http, config.ServerUrl, config.Token);
    return new VaultRepository(remote, FileVaultKeyStore.For(store)).ReadAsync(ct);
}

// Interactive commands end with the "update available" notice, checked at most once a day.
async Task<int> WithUpdateNoticeAsync(int exitCode)
{
    await UpdateNotices.PrintIfAvailableAsync(store, shutdown.Token);
    return exitCode;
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
          doctor                      Check configuration, Claude Code, server reachability and agent updates.
          update [--check | --yes]    Install the agent version the server publishes, after asking
                                      (--check: only report it; --yes / -y: do not ask).
          mail add                    Add an IMAP account to your encrypted vault (asks for the details;
                                      the first one creates the vault and asks for its passphrase).
          mail list                   List your mail accounts (never prints passwords).
          mail remove <name>          Remove a mail account.
          mail test <name>            Log in to a mail account and list its folders.
          vault unlock                Enter the vault passphrase once on this machine (the mail tools need it).
          vault lock                  Forget the vault key on this machine.
          vault status                Show whether the vault exists and is unlocked here.
          vault reset                 Replace the vault with an empty one under a new passphrase
                                      (if the passphrase is lost; the mail accounts must be added again).
          version, --version          Print the agent version.
          mcp-hooks                   Stdio MCP server for local hooks and the read-only mail tools
                                      (started by Claude Code).
        """);
    return 2;
}
