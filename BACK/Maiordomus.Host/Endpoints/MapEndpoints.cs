using Maiordomus.Host.Endpoints.Admin;
using Maiordomus.Host.Endpoints.Agent;
using Maiordomus.Host.Endpoints.Auth;
using Maiordomus.Host.Endpoints.Health;
using Maiordomus.Host.Endpoints.Notify;
using Maiordomus.Host.Endpoints.Telegram;
using Maiordomus.Host.Endpoints.Tokens;
using Maiordomus.Host.Mcp;

namespace Maiordomus.Host.Endpoints;

public static class MapEndpoints
{
    public static WebApplication MapApiEndpoints(this WebApplication app)
    {
        app.MapHealth();
        // Outside /api: users paste "irm <server>/install.ps1 | iex", so the path stays short.
        app.MapAgentInstallScript();

        var api = app.MapGroup("/api");
        api.MapAuth();
        api.MapAdmin();
        api.MapTokens();
        api.MapAgent();
        api.MapTelegram();
        api.MapNotify();
        api.MapMaiordomusMcp();

        return app;
    }
}
