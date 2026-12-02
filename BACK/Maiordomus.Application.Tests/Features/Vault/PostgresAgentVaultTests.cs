using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Vault.GetVault;
using Maiordomus.Application.Features.Vault.SaveVault;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Vault;

/// <summary>
/// The SQL half of the vault: the 0.0.9 constraints, the cascade from users, and the two races the handler maps to 409
/// (the revision concurrency token and SQLSTATE 23505 on the first insert), which only real Postgres reproduces. Runs only
/// against a disposable database named by MAIORDOMUS_TEST_CONNECTION_STRING; every test uses a fresh user.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresAgentVaultTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"{ConnectionStringVariable} is not set.");
        new DataBaseInitializer(value!, NullLogger<DataBaseInitializer>.Instance).Initialize();
        return value!;
    }

    private static Func<MaiordomusDbContext> Opener(string connectionString, Barrier? barrier = null)
    {
        var builder = new DbContextOptionsBuilder<MaiordomusDbContext>()
            .UseNpgsql(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        if (barrier is not null)
        {
            builder.AddInterceptors(new FirstReadBarrier<User>(barrier));
        }

        var options = builder.Options;
        return () => new MaiordomusDbContext(options);
    }

    private static async Task<Guid> NewUserAsync(Func<MaiordomusDbContext> open)
    {
        var id = Guid.NewGuid();
        await using var db = open();
        db.Add(new User { Id = id, Email = $"{id:N}@example.com", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private static Task<SaveVaultResponse> SaveAsync(MaiordomusDbContext db, Guid user, int expected, string blob) =>
        new SaveVaultHandler(db, TimeProvider.System).ExecuteAsync(Ct, new SaveVaultRequest(user, expected, blob));

    [Fact]
    public async Task The_blob_length_check_and_revision_check_hold_in_the_database_itself()
    {
        var open = Opener(ConnectionString());
        var user = await NewUserAsync(open);

        await using (var db = open())
        {
            db.Add(new AgentVault { UserId = user, Blob = new string('x', 65_537), Revision = 1, UpdatedAt = DateTimeOffset.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        await using (var db = open())
        {
            db.Add(new AgentVault { UserId = user, Blob = "blob", Revision = 0, UpdatedAt = DateTimeOffset.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        await using (var db = open())
        {
            db.Add(new AgentVault { UserId = user, Blob = "", Revision = 1, UpdatedAt = DateTimeOffset.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        await using (var db = open())
        {
            Assert.Equal(1, (await SaveAsync(db, user, 0, new string('x', 65_536))).Revision);
        }
    }

    [Fact]
    public async Task Deleting_the_user_deletes_the_vault()
    {
        var open = Opener(ConnectionString());
        var user = await NewUserAsync(open);
        await using (var db = open())
        {
            await SaveAsync(db, user, 0, "blob");
        }

        await using (var db = open())
        {
            await db.Set<User>().Where(u => u.Id == user).ExecuteDeleteAsync(Ct);
        }

        await using (var db = open())
        {
            Assert.False(await db.Set<AgentVault>().AnyAsync(v => v.UserId == user, Ct));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetVaultHandler(db).ExecuteAsync(Ct, new GetVaultRequest(user)));
        }
    }

    [Fact]
    public async Task A_stale_update_loses_on_the_revision_token()
    {
        var connection = ConnectionString();
        var open = Opener(connection);
        var user = await NewUserAsync(open);
        await using (var db = open())
        {
            await SaveAsync(db, user, 0, "blob-1");
        }

        // Two writers read revision 1; the second save matches no row any more.
        await using var first = open();
        await using var second = open();
        var tracked = await second.Set<AgentVault>().AsTracking().SingleAsync(v => v.UserId == user, Ct);
        await SaveAsync(first, user, 1, "blob-2");
        tracked.Blob = "late";
        tracked.Revision = 2;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Two_first_writers_get_one_success_and_one_conflict_from_the_primary_key()
    {
        var connection = ConnectionString();
        var user = await NewUserAsync(Opener(connection));
        using var barrier = new Barrier(2);
        var open = Opener(connection, barrier);

        async Task<Exception?> Create(string blob)
        {
            await using var db = open();
            try
            {
                // Reading the user row trips the barrier: both requests have checked "no vault yet" before either inserts.
                _ = await db.Set<User>().FirstAsync(u => u.Id == user, Ct);
                await SaveAsync(db, user, 0, blob);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        var results = await Task.WhenAll(
            Task.Factory.StartNew(() => Create("desk"), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap(),
            Task.Factory.StartNew(() => Create("laptop"), Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap());

        Assert.Single(results, r => r is null);
        Assert.Equal(ErrorCodes.VaultRevisionConflict, Assert.IsType<ConflictException>(Assert.Single(results, r => r is not null)).Code);
    }

    [Fact]
    public async Task Only_sqlstate_23505_counts_as_a_unique_violation()
    {
        var open = Opener(ConnectionString());
        var user = await NewUserAsync(open);
        await using var db = open();

        db.Add(new AgentVault { UserId = Guid.NewGuid(), Blob = "orphan", Revision = 1, UpdatedAt = DateTimeOffset.UtcNow });
        var foreignKey = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));

        Assert.False(db.IsUniqueViolation(foreignKey));
        Assert.NotEqual(Guid.Empty, user);
    }
}
