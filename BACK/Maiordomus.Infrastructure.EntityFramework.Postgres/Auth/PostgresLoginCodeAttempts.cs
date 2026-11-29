using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Infrastructure.EntityFramework.Postgres.Auth;

/// <summary>
/// One conditional <c>UPDATE ... SET attempts = attempts + 1 WHERE id = @id AND consumed_at IS NULL
/// AND attempts &lt; @max</c>. Postgres locks the row and re-checks the predicate for every concurrent
/// update, so parallel guesses are counted one by one and none gets past the limit.
/// </summary>
public sealed class PostgresLoginCodeAttempts(IMaiordomusDb db) : ILoginCodeAttempts
{
    public async Task<bool> TryCountAsync(CancellationToken ct, Guid loginCodeId, int maxAttempts) =>
        await db.Set<LoginCode>()
            .Where(c => c.Id == loginCodeId && c.ConsumedAt == null && c.Attempts < maxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Attempts, c => c.Attempts + 1), ct) == 1;
}
