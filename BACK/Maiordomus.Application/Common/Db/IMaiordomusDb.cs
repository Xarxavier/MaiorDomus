using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maiordomus.Application.Common.Db;

/// <summary>
/// The persistence port. Handlers query through it; the Postgres adapter implements it with EF Core,
/// so the Application layer knows EF Core abstractions but never the database provider.
/// Features reach their tables through <see cref="Set{TEntity}"/>; entity mappings live in the
/// infrastructure project as IEntityTypeConfiguration classes, picked up automatically.
/// </summary>
public interface IMaiordomusDb
{
    DbSet<TEntity> Set<TEntity>() where TEntity : class;

    /// <summary>True when the database answers. Used by the readiness endpoint only.</summary>
    Task<bool> CanConnectAsync(CancellationToken ct);

    Task<int> SaveChangesAsync(CancellationToken ct);

    /// <summary>Starts a transaction for operations that must apply together.</summary>
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct);
}
