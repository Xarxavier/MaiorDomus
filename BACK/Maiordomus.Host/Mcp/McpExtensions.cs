using Maiordomus.Host.Security;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Maiordomus.Host.Mcp;

/// <summary>
/// The MCP server each user's Claude talks to (<c>/api/mcp</c>, streamable HTTP).
/// <para>
/// Tools are discovered from this assembly: a feature adds a <c>[McpServerToolType]</c> class under
/// <c>Mcp/Tools/</c> and it is served, with no edit here.
/// </para>
/// <para>
/// Stateless mode: every POST is self-contained and no session lives in server memory. An agent run is
/// one short headless Claude invocation, so sessions would buy nothing and would break across restarts
/// or several server instances. The cost is no server-to-client requests (sampling, elicitation), which
/// these tools do not need.
/// </para>
/// </summary>
public static class McpExtensions
{
    public const string Route = "/mcp";

    public static IServiceCollection AddMaiordomusMcp(this IServiceCollection services)
    {
        // Tools read the caller from the current request; they never take a user id argument.
        services.AddHttpContextAccessor();
        services.AddMcpServer(options =>
                options.ServerInfo = new Implementation { Name = "maiordomus", Version = typeof(McpExtensions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithToolsFromAssembly(typeof(McpExtensions).Assembly);
        return services;
    }

    /// <summary>
    /// Maps the endpoint under <paramref name="api"/>. Personal access tokens only: the session cookie is
    /// for the browser panel, and accepting it here would let any page the user visits drive these tools.
    /// </summary>
    public static RouteGroupBuilder MapMaiordomusMcp(this RouteGroupBuilder api)
    {
        api.MapMcp(Route).RequireAuthorization(new AuthorizationPolicyBuilder(AuthSchemes.Token)
            .RequireAuthenticatedUser()
            .Build());
        return api;
    }
}
