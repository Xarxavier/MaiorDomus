using Maiordomus.Agent.Application;
using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Bridge;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Updates;
using Maiordomus.Agent.Infrastructure.Workspace;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Cli;

/// <summary>
/// Connects to the server and serves prompts until cancelled, reconnecting with backoff. When the server puts
/// the assistant to sleep it stays disconnected, with its terminal bridges stopped, and only polls the server
/// every 30 seconds until it is awake again.
/// </summary>
internal static class RunCommand
{
    public static async Task<int> RunAsync(AgentConfigStore store, CancellationToken ct)
    {
        var config = store.Load();
        var missing = AgentConfigStore.MissingRequired(config);
        if (missing.Count > 0)
        {
            Console.Error.WriteLine($"Config incomplete ({string.Join(", ", missing)}). Use: maiordomus-agent config set <key> <value>");
            return 2;
        }

        // A config file edited by hand (or written by an older version) may still hold a plain http URL.
        if (AgentEndpoints.ServerUrlProblem(config.ServerUrl) is { } urlProblem)
        {
            Console.Error.WriteLine(urlProblem);
            return 2;
        }

        if (ClaudeCliRunner.ShellScriptProblem(config.ClaudePath, CommandResolver.Current()) is { } problem)
        {
            Console.Error.WriteLine(problem);
            return 2;
        }

        var claudeVersion = await ClaudeCliRunner.GetVersionAsync(config.ClaudePath, ct) ?? "unknown";
        var runner = new ClaudeCliRunner(config, store.Directory, HooksServerCommand.ForCurrentProcess());
        var processor = new PromptProcessor(runner, TimeProvider.System, PromptProcessor.DefaultTimeout, ConsoleLog.Write);
        var machine = AgentConfigStore.MachineName(config);
        // Terminals that expose the bridge are served only once the server said Work is on (work_enabled, sent on
        // every connect), across reconnects, until the user turns Work off or puts the assistant to sleep.
        // Each tab also carries its project, the git remote of its folder, so the server can group chats per repository.
        var projects = new GitProjectResolver(TimeProvider.System);
        await using var bridge = new BridgeManager(
            BridgeDiscovery.ResolveDirectory(), machine, BridgeDiscovery.IsProcessAlive, ConsoleLog.Write, projectOf: projects.ProjectOf);
        // Repositories the user confirms cloning from chat go under the local projects root only.
        var workspace = new WorkspaceCloner(AgentConfigStore.ProjectsRoot(config), config.CloneLayout, new GitProcessRunner(), ConsoleLog.Write);
        var session = new AgentSession(processor, bridge, workspace, workSwitch: bridge, log: ConsoleLog.Write);
        // One client for the whole run: while asleep it makes the only request the agent sends, holding no socket between polls.
        using var http = AgentStateClient.CreateHttpClient();
        var dormant = new DormantWaiter(new AgentStateClient(http, AgentEndpoints.State(config.ServerUrl!), config.Token!), TimeProvider.System, ConsoleLog.Write);
        var hello = new HelloFrame(AgentInfo.Version, claudeVersion, machine, HelloFrame.AgentCapabilities);
        var uri = AgentEndpoints.WebSocket(config.ServerUrl!);
        var backoff = new ReconnectBackoff();

        ConsoleLog.Write($"maiordomus-agent {AgentInfo.Version}, claude {claudeVersion}, machine {machine}, server {uri}");

        // A newer published agent is announced at startup (a visible block in an interactive console) and then logged
        // once a day, which is all a headless autostarted agent can do. The check never throws nor delays the loop.
        using var updateHttp = AgentUpdateChecker.CreateHttpClient();
        using var stopUpdates = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var updates = UpdateNotices.CheckerFor(store, updateHttp) is { } checker
            ? new UpdateWatcher(checker, TimeProvider.System, StartupNotice, ConsoleLog.Write).RunAsync(stopUpdates.Token)
            : Task.CompletedTask;
        while (!ct.IsCancellationRequested)
        {
            var asleep = false;
            try
            {
                await using var connection = await WebSocketAgentConnection.ConnectAsync(uri, config.Token!, machine, HelloFrame.AgentCapabilities, ConsoleLog.Write, ct);
                ConsoleLog.Write("Connected.");
                var connectedAt = TimeProvider.System.GetTimestamp();
                try
                {
                    asleep = await session.RunAsync(connection, hello, ct) == SessionEnd.Asleep;
                }
                finally
                {
                    backoff.ConnectionEnded(TimeProvider.System.GetElapsedTime(connectedAt));
                }

                ConsoleLog.Write(asleep ? "The assistant was put to sleep: disconnecting." : "Server closed the connection.");
            }
            catch (AgentAsleepException)
            {
                asleep = true;
                await bridge.StopAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                ConsoleLog.Write($"Connection lost: {ex.Message}");
            }

            if (asleep)
            {
                // The connection is closed and the bridges are stopped; only the state poll runs from here.
                ConsoleLog.Write("Asleep. Checking every 30 s whether to wake up (send /wake in the chat).");
                try
                {
                    await dormant.WaitUntilAwakeAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // The bridges start again only when the server says Work is on, right after this connect.
                ConsoleLog.Write("Awake again: reconnecting.");
                backoff.Reset();
                continue;
            }

            var delay = backoff.NextDelay();
            ConsoleLog.Write($"Reconnecting in {delay.TotalSeconds:0.0} s.");
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        await stopUpdates.CancelAsync();
        await updates;
        await bridge.StopAsync();
        ConsoleLog.Write("Stopped.");
        return 0;
    }

    private static void StartupNotice(string notice)
    {
        if (UpdateNotices.IsInteractive)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine(notice);
            Console.Error.WriteLine();
        }
        else
        {
            ConsoleLog.Write(notice);
        }
    }
}
