using Maiordomus.Host.Endpoints.Admin;
using Maiordomus.Host.Endpoints.Agent;
using Maiordomus.Host.Endpoints.Auth;
using Maiordomus.Host.Endpoints.Health;
using Maiordomus.Host.Endpoints.Telegram;
using Maiordomus.Host.Endpoints.Tokens;
using Maiordomus.Host.Mcp;

namespace Maiordomus.Host.Endpoints;

public static class MapEndpoints
{
    public static WebApplication MapApiEndpoints(this WebApplication app)
    {
        app.MapHealth();

        var api = app.MapGroup("/api");
        api.MapAuth();
        api.MapAdmin();
        api.MapTokens();
        api.MapAgent();
        api.MapTelegram();
        api.MapMaiordomusMcp();

        return app;
    }
}
