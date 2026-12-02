namespace Maiordomus.Agent.Infrastructure.Connection;

/// <summary>Server routes the agent uses, all derived from the configured <c>serverUrl</c>.</summary>
internal static class AgentEndpoints
{
    /// <summary>Hosts where plain http is tolerated: traffic never leaves the machine (local development).</summary>
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    public static bool IsValidServerUrl(string? serverUrl) => ServerUrlProblem(serverUrl) is null;

    /// <summary>
    /// Why <paramref name="serverUrl"/> cannot be used, or null when it can. Plain http is refused for any
    /// remote host because the bearer token travels in every request (WebSocket upgrade and MCP calls).
    /// </summary>
    public static string? ServerUrlProblem(string? serverUrl)
    {
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "serverUrl must be an absolute https URL.";
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !LoopbackHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
        {
            return "serverUrl must use https: the token is sent with every request. Plain http is only allowed for localhost, 127.0.0.1 or [::1].";
        }

        return null;
    }

    public static Uri WebSocket(string serverUrl)
    {
        var builder = new UriBuilder(Combine(serverUrl, "api/agent/ws"));
        builder.Scheme = builder.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
        return builder.Uri;
    }

    public static Uri Mcp(string serverUrl) => Combine(serverUrl, "api/mcp");

    public static Uri Notify(string serverUrl) => Combine(serverUrl, "api/notify");

    /// <summary>Polled by a sleeping agent to learn when to reconnect.</summary>
    public static Uri State(string serverUrl) => Combine(serverUrl, "api/agent/state");

    /// <summary>The user's client-side encrypted vault (mail accounts): an opaque blob with a revision.</summary>
    public static Uri Vault(string serverUrl) => Combine(serverUrl, "api/agent/vault");

    public static Uri HealthLive(string serverUrl) => Combine(serverUrl, "health/live");

    /// <summary>The published agent build: <c>{ version, file, sha256, size, date }</c>. Anonymous.</summary>
    public static Uri AgentManifest(string serverUrl) => Combine(serverUrl, "downloads/agent.json");

    /// <summary>The Windows installer bound to this server; running it again updates the agent in place.</summary>
    public static Uri InstallScript(string serverUrl) => Combine(serverUrl, "install.ps1");

    private static Uri Combine(string serverUrl, string relative)
    {
        if (ServerUrlProblem(serverUrl) is { } problem)
        {
            throw new ArgumentException(problem, nameof(serverUrl));
        }

        // A trailing slash keeps a base path (reverse proxy prefix) when combining.
        return new Uri(new Uri(serverUrl.TrimEnd('/') + "/"), relative);
    }
}
