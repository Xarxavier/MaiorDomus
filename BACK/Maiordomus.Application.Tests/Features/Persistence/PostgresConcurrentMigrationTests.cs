using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Maiordomus.Application.Tests.Features.Persistence;

/// <summary>
/// Migration runs that start together (parallel test classes, several server instances) must not collide in the
/// Postgres catalog or journal a script twice. Runs only against a disposable server named by
/// MAIORDOMUS_TEST_CONNECTION_STRING; the test creates and drops its own database there.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresConcurrentMigrationTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";
    private const int Runs = 4;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Concurrent_runs_on_a_fresh_database_all_succeed_and_journal_each_script_once()
    {
        var value = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"{ConnectionStringVariable} is not set.");

        var name = $"md_concurrent_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(value))
        {
            await admin.OpenAsync(Ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync(Ct);
        }

        var fresh = new NpgsqlConnectionStringBuilder(value) { Database = name }.ConnectionString;
        try
        {
            using var start = new Barrier(Runs);
            var runs = Enumerable.Range(0, Runs).Select(_ => Task.Run(() =>
            {
                start.SignalAndWait(Ct);
                new DataBaseInitializer(fresh, NullLogger<DataBaseInitializer>.Instance).Initialize();
            }, Ct)).ToArray();

            await Task.WhenAll(runs);

            var embedded = typeof(DataBaseInitializer).Assembly.GetManifestResourceNames()
                .Count(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase));
            await using var db = new NpgsqlConnection(fresh);
            await db.OpenAsync(Ct);
            await using var journal = new NpgsqlCommand(
                "SELECT count(*), count(DISTINCT scriptname) FROM public.schemaversions", db);
            await using var reader = await journal.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            Assert.Equal(embedded, reader.GetInt64(0));
            Assert.Equal(embedded, reader.GetInt64(1));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(value);
            await admin.OpenAsync(Ct);
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync(Ct);
        }
    }
}
