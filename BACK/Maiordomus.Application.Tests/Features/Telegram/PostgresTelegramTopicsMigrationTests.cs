using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// Migration 0.0.11 on real Postgres: duplicate topics of one normalized key collapse onto the most recently used row,
/// the others are retired (kept, so /topics_reset can still delete them), and the unique index then refuses a new
/// duplicate. The script is idempotent, so it is run again over rows inserted with the index dropped, all inside a
/// transaction that is rolled back. Runs only against a disposable database named by MAIORDOMUS_TEST_CONNECTION_STRING.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresTelegramTopicsMigrationTests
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

    private static string Script()
    {
        var assembly = typeof(DataBaseInitializer).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".0.0.11.sql", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(Ct);
    }

    [Fact]
    public async Task Duplicates_collapse_onto_the_most_recently_used_topic_and_the_index_refuses_new_ones()
    {
        await using var connection = new NpgsqlConnection(ConnectionString());
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var user = Guid.NewGuid();
        var other = Guid.NewGuid();
        var chat = Random.Shared.NextInt64(1_000_000_000, 9_000_000_000);
        var otherChat = chat + 1;

        await ExecAsync(connection, transaction, "DROP INDEX maiordomus.telegram_topics_user_normalized_key_idx");
        foreach (var (id, linkedChat) in new[] { (user, chat), (other, otherChat) })
        {
            await ExecAsync(connection, transaction,
                "INSERT INTO maiordomus.users (id, email, created_at) VALUES ($1, $2, now())", id, $"{id:N}@example.com");
            await ExecAsync(connection, transaction,
                "INSERT INTO maiordomus.telegram_links (user_id, chat_id, linked_at) VALUES ($1, $2, now())", id, linkedChat);
        }

        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var rows = new (Guid User, long Chat, string Key, int Thread, int UpdatedMinutes)[]
        {
            (user, chat, "github.com/owner/maiordomus", 10, 1),
            (user, chat, "GitHub.com/Owner/MaiorDomus", 11, 5),             // newest of the three: keeps the key
            (user, chat, " github.com/owner/maiordomus ", 12, 3),
            (user, chat, "ssh.dev.azure.com/v3/org/proj/web", 20, 9),      // newest: keeps the key, normalized
            (user, chat, "org.visualstudio.com/DefaultCollection/proj/_git/web", 21, 2),
            (user, chat, "dev.azure.com/org/proj/_git/web", 22, 4),
            (user, chat, "assistant", 30, 0),
            (user, chat, "Tools.CMD", 31, 0),                               // alone: only lowercased
            (other, otherChat, "github.com/owner/maiordomus", 40, 0),      // another user's: untouched
        };
        foreach (var row in rows)
        {
            var at = start.AddMinutes(row.UpdatedMinutes);
            await ExecAsync(connection, transaction,
                "INSERT INTO maiordomus.telegram_topics (user_id, key, chat_id, thread_id, title, created_at, updated_at) VALUES ($1, $2, $3, $4, 'repo', $5, $5)",
                row.User, row.Key, row.Chat, row.Thread, at);
        }

        await ExecAsync(connection, transaction, Script());
        await ExecAsync(connection, transaction, Script());

        var stored = new Dictionary<(Guid, int), string>();
        await using (var read = new NpgsqlCommand("SELECT user_id, thread_id, key FROM maiordomus.telegram_topics WHERE user_id = ANY($1)", connection, transaction))
        {
            read.Parameters.Add(new NpgsqlParameter { Value = new[] { user, other } });
            await using var reader = await read.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                stored[(reader.GetGuid(0), reader.GetInt32(1))] = reader.GetString(2);
            }
        }

        Assert.Equal("github.com/owner/maiordomus", stored[(user, 11)]);
        Assert.Equal($"retired:{chat}:10", stored[(user, 10)]);
        Assert.Equal($"retired:{chat}:12", stored[(user, 12)]);
        Assert.Equal("dev.azure.com/org/proj/_git/web", stored[(user, 20)]);
        Assert.Equal($"retired:{chat}:21", stored[(user, 21)]);
        Assert.Equal($"retired:{chat}:22", stored[(user, 22)]);
        Assert.Equal("assistant", stored[(user, 30)]);
        Assert.Equal("tools.cmd", stored[(user, 31)]);
        Assert.Equal("github.com/owner/maiordomus", stored[(other, 40)]);
        Assert.Equal(9, stored.Count);

        await ExecAsync(connection, transaction, "SAVEPOINT duplicate");
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecAsync(connection, transaction,
            "INSERT INTO maiordomus.telegram_topics (user_id, key, chat_id, thread_id, title, created_at, updated_at) VALUES ($1, 'Assistant', $2, 99, 'x', now(), now())",
            user, chat));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        await ExecAsync(connection, transaction, "ROLLBACK TO SAVEPOINT duplicate");

        await transaction.RollbackAsync(Ct);
    }
}
