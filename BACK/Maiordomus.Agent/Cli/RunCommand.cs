using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Bridge;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Workspace;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Cli;

/// <summary>Connects to the server and serves prompts until cancelled, reconnecting with backoff.</summary>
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
        // Terminals that expose the bridge are found and served for the whole run, across server reconnects.
        await using var bridge = new BridgeManager(BridgeDiscovery.ResolveDirectory(), machine, BridgeDiscovery.IsProcessAlive, ConsoleLog.Write);
        using var stopBridge = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bridgeLoop = bridge.RunAsync(stopBridge.Token);
        // Repositories the user confirms cloning from chat go under the local projects root only.
        var workspace = new WorkspaceCloner(AgentConfigStore.ProjectsRoot(config), config.CloneLayout, new GitProcessRunner(), ConsoleLog.Write);
        var session = new AgentSession(processor, bridge, workspace);
        var hello = new HelloFrame(AgentInfo.Version, claudeVersion, machine);
        var uri = AgentEndpoints.WebSocket(config.ServerUrl!);
        var backoff = new ReconnectBackoff();

        ConsoleLog.Write($"maiordomus-agent {AgentInfo.Version}, claude {claudeVersion}, machine {machine}, server {uri}");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await WebSocketAgentConnection.ConnectAsync(uri, config.Token!, machine, ConsoleLog.Write, ct);
                ConsoleLog.Write("Connected.");
                backoff.Reset();
                await session.RunAsync(connection, hello, ct);
                ConsoleLog.Write("Server closed the connection.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                ConsoleLog.Write($"Connection lost: {ex.Message}");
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

        await stopBridge.CancelAsync();
        await bridgeLoop;
        ConsoleLog.Write("Stopped.");
        return 0;
    }
}
