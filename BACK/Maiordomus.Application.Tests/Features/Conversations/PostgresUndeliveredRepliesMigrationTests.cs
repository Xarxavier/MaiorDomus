using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Maiordomus.Application.Tests.Features.Conversations;

/// <summary>
/// Migration 0.0.13 on real Postgres: the index of undelivered replies exists and running the script again is harmless.
/// Runs only against a disposable database named by MAIORDOMUS_TEST_CONNECTION_STRING.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresUndeliveredRepliesMigrationTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_0_0_13_is_applied_and_running_it_again_is_harmless()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), $"{ConnectionStringVariable} is not set.");
        new DataBaseInitializer(connectionString!, NullLogger<DataBaseInitializer>.Instance).Initialize();
        var assembly = typeof(DataBaseInitializer).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".0.0.13.sql", StringComparison.Ordinal));
        string script;
        using (var reader = new StreamReader(assembly.GetManifestResourceStream(name)!))
        {
            script = await reader.ReadToEndAsync(Ct);
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using (var again = new NpgsqlCommand(script, connection))
        {
            await again.ExecuteNonQueryAsync(Ct);
        }

        await using var index = new NpgsqlCommand(
            "SELECT count(*) FROM pg_indexes WHERE schemaname = 'maiordomus' AND indexname = 'messages_undelivered_replies_idx'", connection);
        Assert.Equal(1L, (long)(await index.ExecuteScalarAsync(Ct))!);
    }
}
