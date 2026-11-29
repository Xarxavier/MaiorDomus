using Maiordomus.Application.Common.Db;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Host.Persistence;

public static class InMemoryPersistence
{
    /// <summary>Development-only database (DB_PROVIDER=InMemory): no Postgres, no migrations, data dies with the process.</summary>
    public static IServiceCollection AddMaiordomusInMemoryPersistence(this IServiceCollection services)
    {
        services.AddDbContext<MaiordomusDbContext>(options => options
            .UseInMemoryDatabase("maiordomus-dev")
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
        services.AddScoped<IMaiordomusDb>(sp => sp.GetRequiredService<MaiordomusDbContext>());
        return services;
    }
}
