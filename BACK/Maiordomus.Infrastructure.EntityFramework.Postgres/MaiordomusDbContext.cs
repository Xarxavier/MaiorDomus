using Maiordomus.Application.Common.Db;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres;

/// <summary>
/// EF Core adapter for <see cref="IMaiordomusDb"/>. It only maps the schema DbUp creates
/// (<c>Migrations/*.sql</c>); it never creates or migrates tables itself.
/// </summary>
public class MaiordomusDbContext(DbContextOptions<MaiordomusDbContext> options) : DbContext(options), IMaiordomusDb
{
    /// <summary>Every table lives in this Postgres schema.</summary>
    public const string Schema = "maiordomus";

    // SaveChangesAsync(CancellationToken) of the port is DbContext's own.
    public virtual Task<bool> CanConnectAsync(CancellationToken ct) => Database.CanConnectAsync(ct);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(MaiordomusDbContext).Assembly);
    }
}
