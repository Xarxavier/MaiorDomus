using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres;

public static class ServiceExtensions
{
    public const string ConnectionStringName = "Maiordomus";

    /// <summary>Registers the EF Core context (as <see cref="IMaiordomusDb"/> too) and the DbUp runner.</summary>
    public static IServiceCollection AddMaiordomusPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName);

        // appsettings.json ships the key empty, so a null check alone would let an unconfigured
        // host reach DbUp and fail there with an unrelated message.
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string 'ConnectionStrings:{ConnectionStringName}' is not configured. "
                + "Set DB_HOST/DB_PORT/DB_NAME/DB_USER/DB_PASSWORD, or locally: dotnet user-secrets "
                + $"--project Maiordomus.Host set \"ConnectionStrings:{ConnectionStringName}\" \"Host=localhost;Database=maiordomus;...\"");
        }

        // Queries default to no tracking; a handler that writes asks for tracking.
        services.AddDbContext<MaiordomusDbContext>(options => options
            .UseNpgsql(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
        services.AddScoped<IMaiordomusDb>(sp => sp.GetRequiredService<MaiordomusDbContext>());
        services.AddScoped<IObservationSearch, PostgresObservationSearch>();
        services.AddScoped<IMessageSearch, PostgresMessageSearch>();
        services.AddScoped<ILoginCodeAttempts, PostgresLoginCodeAttempts>();

        services.AddSingleton(sp => new DataBaseInitializer(
            connectionString,
            sp.GetRequiredService<ILogger<DataBaseInitializer>>()));

        return services;
    }

    public static WebApplication MigrateDatabase(this WebApplication app)
    {
        app.Services.GetRequiredService<DataBaseInitializer>().Initialize();
        return app;
    }
}
