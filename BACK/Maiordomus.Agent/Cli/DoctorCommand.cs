using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Hooks;
using Maiordomus.Agent.Infrastructure.Updates;
using Maiordomus.Agent.Infrastructure.Vault;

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
            var loaded = HooksFile.LoadWithWarnings(store.HooksPath);
            Report(true, File.Exists(store.HooksPath) ? $"hooks.json: {loaded.Hooks.Count} hook(s)" : "hooks.json: none (optional)");
            foreach (var warning in loaded.Warnings)
            {
                Console.WriteLine($"[warn] {warning}");
            }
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
                if (config.Token is not null)
                {
                    Console.WriteLine(await VaultLineAsync(store, ct));
                }

                using var http = AgentUpdateChecker.CreateHttpClient();
                if (UpdateNotices.CheckerFor(store, http) is { } checker)
                {
                    var update = await checker.CheckAsync(force: false, ct);
                    Console.WriteLine(VersionLine(update));
                    UpdateNotices.Write(Console.Out, update);
                }
            }
        }

        return failures == 0 ? 0 : 1;
    }

    /// <summary>The agent version check: a warning, never a failure, when the server publishes a newer agent.</summary>
    public static string VersionLine(UpdateCheckResult update) => update switch
    {
        { UpdateAvailable: true } => $"[warn] agent {update.CurrentVersion}, {update.LatestVersion} available",
        { LatestVersion: null } => $"[ok] agent {update.CurrentVersion} (latest version unknown)",
        _ => $"[ok] agent {update.CurrentVersion} (up to date)",
    };

    /// <summary>The mail vault: informational, never a failure (mail is optional). Prints no secret.</summary>
    private static async Task<string> VaultLineAsync(AgentConfigStore store, CancellationToken ct)
    {
        using var http = HttpVaultRemote.CreateHttpClient();
        if (VaultSetup.Repository(store, http, TextWriter.Null) is not { } vault)
        {
            return "[warn] vault: not checked (incomplete config)";
        }

        try
        {
            var status = await vault.StatusAsync(ct);
            return $"[{(status.State is VaultState.None or VaultState.Unlocked ? "ok" : "warn")}] {VaultSetup.Describe(status)}";
        }
        catch (VaultException ex)
        {
            return $"[warn] vault: {ex.Message}";
        }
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
