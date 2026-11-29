using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maiordomus.Application.Tests.Support;

/// <summary>
/// One in-memory database a test can open several contexts on: one for the handler under test and
/// fresh ones to arrange rows and to assert what was really saved.
/// </summary>
public sealed class TestDb
{
    private readonly DbContextOptions<MaiordomusDbContext> _options =
        InMemoryDb.Options(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());

    public MaiordomusDbContext New() => new(_options);

    /// <summary>
    /// Opens contexts with interceptors, for tests that need to steer timing (see <see cref="FirstReadBarrier{TEntity}"/>).
    /// The options are built once because EF Core builds one internal service provider per options set.
    /// </summary>
    public Func<MaiordomusDbContext> With(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MaiordomusDbContext>(_options).AddInterceptors(interceptors).Options;
        return () => new MaiordomusDbContext(options);
    }

    public async Task AddAsync(params object[] rows)
    {
        await using var db = New();
        db.AddRange(rows);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async Task<List<T>> AllAsync<T>() where T : class
    {
        await using var db = New();
        return await db.Set<T>().ToListAsync(TestContext.Current.CancellationToken);
    }
}
