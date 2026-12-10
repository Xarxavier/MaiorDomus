using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maiordomus.Host.Persistence;

public static class InMemoryPersistence
{
    /// <summary>Development-only database (DB_PROVIDER=InMemory): no Postgres, no migrations, data dies with the process.</summary>
    public static IServiceCollection AddMaiordomusInMemoryPersistence(this IServiceCollection services)
    {
        services.AddDbContext<MaiordomusDbContext>(options => options
            .UseInMemoryDatabase("maiordomus-dev")
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IMaiordomusDb>(sp => sp.GetRequiredService<MaiordomusDbContext>());
        services.AddScoped<IObservationSearch, InMemoryObservationSearch>();
        services.AddScoped<IMessageSearch, InMemoryMessageSearch>();
        services.AddScoped<ILoginCodeAttempts, InMemoryLoginCodeAttempts>();
        return services;
    }
}
