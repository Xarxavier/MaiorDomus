using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maiordomus.Application.Tests.Support;

/// <summary>EF in-memory options for handler and host tests. Rules that live only in SQL need Postgres tests instead.</summary>
public static class InMemoryDb
{
    public static DbContextOptions<MaiordomusDbContext> Options(string name, InMemoryDatabaseRoot root) =>
        new DbContextOptionsBuilder<MaiordomusDbContext>()
            .UseInMemoryDatabase(name, root)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    public static MaiordomusDbContext Create() =>
        new(Options(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot()));
}
