using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Updates;

namespace Maiordomus.Agent.Cli;

/// <summary>
/// <c>maiordomus-agent update [--check | --yes]</c>: asks the server for its agent version now (ignoring the daily cache)
/// and, when it is newer and the user confirms (or passed <c>--yes</c>), starts the server's Windows installer in a new
/// PowerShell window, which stops this agent, replaces the executable and keeps the configuration. Elsewhere it prints
/// how to update a source build.
/// </summary>
/// <param name="canPrompt">Stdin is a console a person can answer on; otherwise only <c>--yes</c> launches the installer.</param>
internal sealed class UpdateCommand(
    IUpdateChecker checker, IInstallerLauncher launcher, bool isWindows, TextReader input, bool canPrompt, TextWriter output, TextWriter error)
{
    public static readonly string ManualInstructions = """
        On Linux and macOS the agent is built from source. To update it, from your clone of the repository:

          git pull
          dotnet publish BACK/Maiordomus.Agent -c Release -r <runtime, e.g. linux-x64 or osx-arm64> -o <install-dir>

        then restart the agent (for a systemd user unit: systemctl --user restart maiordomus-agent).
        """;

    public static async Task<int> RunAsync(string[] args, AgentConfigStore store, CancellationToken ct)
    {
        if (args is not ([] or ["--check"] or ["--yes"] or ["-y"]))
        {
            Console.Error.WriteLine("Usage: maiordomus-agent update [--check | --yes]");
            return 2;
        }

        var serverUrl = store.Load().ServerUrl;
        if (serverUrl is null || AgentEndpoints.ServerUrlProblem(serverUrl) is { })
        {
            Console.Error.WriteLine(serverUrl is null
                ? "Config incomplete (serverUrl). Use: maiordomus-agent config set serverUrl <url>"
                : AgentEndpoints.ServerUrlProblem(serverUrl));
            return 2;
        }

        using var http = AgentUpdateChecker.CreateHttpClient();
        var checker = UpdateNotices.CheckerFor(store, http)!;
        var command = new UpdateCommand(
            checker, new ProcessInstallerLauncher(), OperatingSystem.IsWindows(), Console.In, !Console.IsInputRedirected, Console.Out, Console.Error);
        return await command.RunAsync(serverUrl, checkOnly: args is ["--check"], assumeYes: args is ["--yes"] or ["-y"], ct);
    }

    public async Task<int> RunAsync(string serverUrl, bool checkOnly, bool assumeYes, CancellationToken ct)
    {
        var result = await checker.CheckAsync(force: true, ct);
        if (result.LatestVersion is null)
        {
            error.WriteLine($"Could not read the published agent version from {AgentEndpoints.AgentManifest(serverUrl)}.");
            return 1;
        }

        if (!result.UpdateAvailable)
        {
            output.WriteLine($"maiordomus-agent {result.CurrentVersion} is up to date (the server publishes {result.LatestVersion}).");
            return 0;
        }

        if (checkOnly)
        {
            output.WriteLine(result.Notice);
            return 0;
        }

        if (!isWindows)
        {
            output.WriteLine($"Update available: {result.CurrentVersion} -> {result.LatestVersion}.");
            output.WriteLine(ManualInstructions);
            return 0;
        }

        var installScript = AgentEndpoints.InstallScript(serverUrl);
        if (WindowsInstaller.Command(installScript) is not { } installer)
        {
            error.WriteLine($"The server URL cannot be passed to PowerShell safely. Run the installer yourself: irm {installScript} | iex");
            return 1;
        }

        if (!assumeYes)
        {
            if (!canPrompt)
            {
                error.WriteLine($"Update available: {result.CurrentVersion} -> {result.LatestVersion}. Not installing without confirmation (no console to ask on).");
                error.WriteLine($"Run 'maiordomus-agent update --yes', or in PowerShell: irm {installScript} | iex");
                return 1;
            }

            output.Write($"Will download and run the installer from {installScript.Host} ({result.CurrentVersion} -> {result.LatestVersion}). Continue? [y/N] ");
            var answer = input.ReadLine()?.Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase) && !string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine("Not updated.");
                return 0;
            }
        }

        if (!launcher.Launch(installer))
        {
            error.WriteLine($"Could not start PowerShell. In a PowerShell window run: irm {installScript} | iex");
            return 1;
        }

        output.WriteLine($"Updating {result.CurrentVersion} -> {result.LatestVersion} in a new PowerShell window.");
        output.WriteLine("The installer stops the running agent, replaces it, keeps your configuration and starts it again when autostart is on.");
        return 0;
    }
}
