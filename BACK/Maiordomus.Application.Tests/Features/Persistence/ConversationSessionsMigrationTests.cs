using System.Globalization;
using System.Text.RegularExpressions;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Maiordomus.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Maiordomus.Application.Tests.Features.Persistence;

/// <summary>
/// Migration 0.0.14. Its backfill recognizes replies of tainted runs by the agent's warning; the literal in the frozen
/// script must be exactly the shared <see cref="TaintedReplyWarning.Prefix"/>. The Postgres part runs only against a
/// disposable database named by MAIORDOMUS_TEST_CONNECTION_STRING.
/// </summary>
public class ConversationSessionsMigrationTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Script()
    {
        var assembly = typeof(DataBaseInitializer).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".0.0.14.sql", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return reader.ReadToEnd();
    }

    [Fact]
    public void The_backfill_looks_for_exactly_the_shared_warning_prefix()
    {
        var literal = Regex.Match(Script(), @"starts_with\(text, E'([^']*)'\)");
        Assert.True(literal.Success);

        var unescaped = Regex.Replace(literal.Groups[1].Value, @"\\u([0-9A-Fa-f]{4})",
            m => ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());

        Assert.Equal(TaintedReplyWarning.Prefix, unescaped);
    }

    [Fact]
    [Trait("Category", "Sql")]
    public async Task Postgres_marks_legacy_warning_replies_tainted_and_running_the_script_again_is_harmless()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connectionString), $"{ConnectionStringVariable} is not set.");
        new DataBaseInitializer(connectionString!, NullLogger<DataBaseInitializer>.Instance).Initialize();

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var warned = Guid.NewGuid();
        var plain = Guid.NewGuid();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO maiordomus.users (id, email, created_at) VALUES (@user, @email, now());
            INSERT INTO maiordomus.conversations (id, user_id, channel, external_chat_id, created_at, updated_at)
                VALUES (@conversation, @user, 'telegram', '1', now(), now());
            INSERT INTO maiordomus.messages (id, conversation_id, user_id, direction, text, status, created_at)
                VALUES (@warned, @conversation, @user, 'outbound', @warnedText, 'delivered', now()),
                       (@plain, @conversation, @user, 'outbound', 'plain reply', 'delivered', now());
            """, connection))
        {
            seed.Parameters.AddWithValue("user", user);
            seed.Parameters.AddWithValue("email", $"{user:N}@example.com");
            seed.Parameters.AddWithValue("conversation", conversation);
            seed.Parameters.AddWithValue("warned", warned);
            seed.Parameters.AddWithValue("plain", plain);
            seed.Parameters.AddWithValue("warnedText", TaintedReplyWarning.Text + "\n\nhi");
            await seed.ExecuteNonQueryAsync(Ct);
        }

        await using (var again = new NpgsqlCommand(Script(), connection))
        {
            await again.ExecuteNonQueryAsync(Ct);
        }

        await using var check = new NpgsqlCommand("SELECT id FROM maiordomus.messages WHERE conversation_id = @conversation AND tainted", connection);
        check.Parameters.AddWithValue("conversation", conversation);
        Assert.Equal(warned, (Guid)(await check.ExecuteScalarAsync(Ct))!);

        await using var cleanup = new NpgsqlCommand("DELETE FROM maiordomus.users WHERE id = @user", connection);
        cleanup.Parameters.AddWithValue("user", user);
        await cleanup.ExecuteNonQueryAsync(Ct);
    }
}
