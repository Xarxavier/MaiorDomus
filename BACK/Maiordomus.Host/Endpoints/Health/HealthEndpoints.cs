using Maiordomus.Application.Common.Db;

namespace Maiordomus.Host.Endpoints.Health;

public static class HealthEndpoints
{
    public static WebApplication MapHealth(this WebApplication app)
    {
        // Liveness for the deploy script: the process is up. Checks no dependency on purpose,
        // so a database outage never makes a deploy roll back a healthy build.
        app.MapGet("/health/live", () => TypedResults.Text("ok"));

        // Readiness: the process can reach its database.
        app.MapGet("/health", async Task<IResult> (IMaiordomusDb db, CancellationToken ct) =>
            await db.CanConnectAsync(ct)
                ? TypedResults.Text("ok")
                : TypedResults.Text("database unreachable", statusCode: StatusCodes.Status503ServiceUnavailable));

        return app;
    }
}
