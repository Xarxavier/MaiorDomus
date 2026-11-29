using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;

/// <summary>
/// Counter for tests and the Development in-memory database, which cannot run <c>ExecuteUpdate</c>.
/// The gate is static because each request gets its own scoped instance; serializing every count in
/// the process gives the same one-by-one guarantee the Postgres row lock gives.
/// </summary>
public sealed class InMemoryLoginCodeAttempts(IMaiordomusDb db) : ILoginCodeAttempts
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<bool> TryCountAsync(CancellationToken ct, Guid loginCodeId, int maxAttempts)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var code = await db.Set<LoginCode>()
                .AsTracking()
                .SingleOrDefaultAsync(c => c.Id == loginCodeId && c.ConsumedAt == null && c.Attempts < maxAttempts, ct);
            if (code is null)
            {
                return false;
            }

            code.Attempts++;
            await db.SaveChangesAsync(ct);
            return true;
        }
        finally
        {
            Gate.Release();
        }
    }
}
