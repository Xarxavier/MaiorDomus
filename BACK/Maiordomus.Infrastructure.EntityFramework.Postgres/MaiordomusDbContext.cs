using Maiordomus.Application.Common.Db;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres;

/// <summary>
/// EF Core adapter for <see cref="IMaiordomusDb"/>. It only maps the schema DbUp creates
/// (<c>Migrations/*.sql</c>); it never creates or migrates tables itself.
/// </summary>
public class MaiordomusDbContext(DbContextOptions<MaiordomusDbContext> options) : DbContext(options), IMaiordomusDb
{
    /// <summary>Every table lives in this Postgres schema.</summary>
    public const string Schema = "maiordomus";

    // Set<TEntity>() and SaveChangesAsync(CancellationToken) of the port are DbContext's own.
    public virtual Task<bool> CanConnectAsync(CancellationToken ct) => Database.CanConnectAsync(ct);

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct) => Database.BeginTransactionAsync(ct);

    /// <summary>
    /// Postgres: a <see cref="DbUpdateException"/> wrapping SQLSTATE 23505. The EF in-memory provider (tests and local runs
    /// without Postgres) has no SQL errors: it throws <see cref="ArgumentException"/> when an inserted key already exists.
    /// </summary>
    public bool IsUniqueViolation(Exception exception) => exception switch
    {
        DbUpdateException { InnerException: PostgresException postgres } => postgres.SqlState == PostgresErrorCodes.UniqueViolation,
        ArgumentException when Database.ProviderName == InMemoryProvider => true,
        _ => false,
    };

    private const string InMemoryProvider = "Microsoft.EntityFrameworkCore.InMemory";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(MaiordomusDbContext).Assembly);
    }
}
