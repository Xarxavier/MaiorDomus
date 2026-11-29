using Maiordomus.Application.Common.Options;
using Maiordomus.Host.Install;
using Microsoft.Extensions.Options;

namespace Maiordomus.Host.Endpoints.Agent;

public static class AgentInstallScriptEndpoint
{
    /// <summary>
    /// GET /install.ps1: the Windows agent installer bound to this server, so a self-hosted instance
    /// installs the agent build it publishes under /downloads. Anonymous on purpose: it holds no
    /// secret, and the user runs it before having any credential on the machine.
    /// </summary>
    public static WebApplication MapAgentInstallScript(this WebApplication app)
    {
        app.MapGet("/install.ps1", IResult (HttpContext context, IOptions<AppOptions> options) =>
            {
                // The configured public URL wins; the request origin covers local development. Both go
                // through the same filter, so a forged Host header cannot inject anything either.
                var serverUrl = InstallScript.SafeUrl(options.Value.PublicBaseUrl, httpsOnly: false)
                    ?? InstallScript.SafeUrl($"{context.Request.Scheme}://{context.Request.Host}", httpsOnly: false);
                if (serverUrl is null)
                {
                    return TypedResults.BadRequest();
                }

                // A copy of an old script would pin an old server URL or manifest logic.
                context.Response.Headers.CacheControl = "no-cache";
                return TypedResults.Text(
                    InstallScript.Render(serverUrl, options.Value.RepositoryUrl),
                    "text/plain; charset=utf-8");
            })
            .AllowAnonymous()
            .ExcludeFromDescription();

        return app;
    }
}
