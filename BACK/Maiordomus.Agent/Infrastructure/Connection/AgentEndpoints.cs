namespace Maiordomus.Agent.Infrastructure.Connection;

/// <summary>Server routes the agent uses, all derived from the configured <c>serverUrl</c>.</summary>
internal static class AgentEndpoints
{
    public static bool IsValidServerUrl(string? serverUrl) =>
        Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static Uri WebSocket(string serverUrl)
    {
        var builder = new UriBuilder(Combine(serverUrl, "api/agent/ws"));
        builder.Scheme = builder.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
        return builder.Uri;
    }

    public static Uri Mcp(string serverUrl) => Combine(serverUrl, "api/mcp");

    public static Uri HealthLive(string serverUrl) => Combine(serverUrl, "health/live");

    private static Uri Combine(string serverUrl, string relative)
    {
        if (!IsValidServerUrl(serverUrl))
        {
            throw new ArgumentException("serverUrl must be an absolute http or https URL.", nameof(serverUrl));
        }

        // A trailing slash keeps a base path (reverse proxy prefix) when combining.
        return new Uri(new Uri(serverUrl.TrimEnd('/') + "/"), relative);
    }
}
