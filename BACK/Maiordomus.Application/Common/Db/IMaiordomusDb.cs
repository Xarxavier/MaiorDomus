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

    /// <summary>
    /// True when <paramref name="exception"/>, thrown by <see cref="SaveChangesAsync"/>, is a primary key or unique
    /// constraint violation (Postgres SQLSTATE 23505), e.g. two requests inserting the same row at once. Provider details
    /// stay in the adapter; anything else is a real failure the caller must let propagate.
    /// </summary>
    bool IsUniqueViolation(Exception exception);
}
