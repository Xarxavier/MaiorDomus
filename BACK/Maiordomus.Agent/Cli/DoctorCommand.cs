using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Cli;

/// <summary>Checks everything <c>run</c> depends on and prints one line per check.</summary>
internal static class DoctorCommand
{
    public static async Task<int> RunAsync(AgentConfigStore store, CancellationToken ct)
    {
        var failures = 0;

        void Report(bool ok, string message)
        {
            Console.WriteLine($"[{(ok ? "ok" : "fail")}] {message}");
            if (!ok)
            {
                failures++;
            }
        }

        Report(File.Exists(store.ConfigPath), $"config file {store.ConfigPath}");
        AgentConfig config;
        try
        {
            config = store.Load();
        }
        catch (AgentConfigException ex)
        {
            Report(false, ex.Message);
            return 1;
        }

        var missing = AgentConfigStore.MissingRequired(config);
        Report(missing.Count == 0, missing.Count == 0 ? "config complete" : $"config missing: {string.Join(", ", missing)}");

        if (config.WorkingDirectory is { } workingDirectory)
        {
            Report(Directory.Exists(workingDirectory), $"working directory {workingDirectory}");
        }

        if (ClaudeCliRunner.ShellScriptProblem(config.ClaudePath, CommandResolver.Current()) is { } problem)
        {
            Report(false, problem);
        }
        else
        {
            var claudeVersion = await ClaudeCliRunner.GetVersionAsync(config.ClaudePath, ct);
            Report(claudeVersion is not null, claudeVersion is not null
                ? $"claude {claudeVersion} ({config.ClaudePath})"
                : $"claude not runnable ({config.ClaudePath}); set claudePath to the Claude Code executable");
        }

        try
        {
            var hooks = HooksFile.Load(store.HooksPath);
            Report(true, File.Exists(store.HooksPath) ? $"hooks.json: {hooks.Count} hook(s)" : "hooks.json: none (optional)");
        }
        catch (HooksFileException ex)
        {
            Report(false, ex.Message);
        }

        if (config.ServerUrl is { } serverUrl)
        {
            if (AgentEndpoints.ServerUrlProblem(serverUrl) is { } urlProblem)
            {
                Report(false, urlProblem);
            }
            else
            {
                Report(await IsReachableAsync(AgentEndpoints.HealthLive(serverUrl), ct), $"server {AgentEndpoints.HealthLive(serverUrl)}");
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static async Task<bool> IsReachableAsync(Uri uri, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using var response = await http.GetAsync(uri, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
