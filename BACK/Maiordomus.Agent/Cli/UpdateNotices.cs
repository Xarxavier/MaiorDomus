using Maiordomus.Agent.Application.Updates;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Updates;

namespace Maiordomus.Agent.Cli;

/// <summary>
/// The "update available" notice of interactive commands, like the one Claude Code prints. It goes to stderr, so the
/// output of <c>--version</c> or <c>config show</c> stays the same for scripts, and only to an interactive console.
/// </summary>
internal static class UpdateNotices
{
    /// <summary>True when a person is looking at the console: stdout is not redirected to a file or pipe.</summary>
    public static bool IsInteractive => !Console.IsOutputRedirected;

    /// <summary>A checker for the configured server, or null when there is no usable <c>serverUrl</c>. Never throws.</summary>
    public static IUpdateChecker? CheckerFor(AgentConfigStore store, HttpClient http)
    {
        try
        {
            var serverUrl = store.Load().ServerUrl;
            return serverUrl is null || AgentEndpoints.ServerUrlProblem(serverUrl) is not null
                ? null
                : new AgentUpdateChecker(http, serverUrl, Path.Combine(store.Directory, AgentUpdateChecker.CacheFileName), TimeProvider.System, AgentInfo.Version);
        }
        catch (AgentConfigException)
        {
            return null;
        }
    }

    /// <summary>Writes the notice block when <paramref name="result"/> has a newer version; true when it did.</summary>
    public static bool Write(TextWriter writer, UpdateCheckResult result)
    {
        if (!result.UpdateAvailable)
        {
            return false;
        }

        writer.WriteLine();
        writer.WriteLine(result.Notice);
        return true;
    }

    /// <summary>After an interactive command: checks (cached, at most once a day) and prints the notice. Never throws.</summary>
    public static async Task PrintIfAvailableAsync(AgentConfigStore store, CancellationToken ct)
    {
        if (!IsInteractive)
        {
            return;
        }

        using var http = AgentUpdateChecker.CreateHttpClient();
        if (CheckerFor(store, http) is { } checker)
        {
            Write(Console.Error, await checker.CheckAsync(force: false, ct));
        }
    }
}
