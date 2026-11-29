namespace Maiordomus.Application.Common.Db;

/// <summary>
/// The persistence port. Handlers query through it; the Postgres adapter implements it with EF Core,
/// so the Application layer knows EF Core abstractions but never the database provider.
/// Entity sets are added here as each feature lands.
/// </summary>
public interface IMaiordomusDb
{
    /// <summary>True when the database answers. Used by the readiness endpoint only.</summary>
    Task<bool> CanConnectAsync(CancellationToken ct);

    Task<int> SaveChangesAsync(CancellationToken ct);
}
