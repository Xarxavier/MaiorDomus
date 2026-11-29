using Maiordomus.Host.Endpoints.Health;

namespace Maiordomus.Host.Endpoints;

public static class MapEndpoints
{
    public static WebApplication MapApiEndpoints(this WebApplication app)
    {
        app.MapHealth();

        return app;
    }
}
