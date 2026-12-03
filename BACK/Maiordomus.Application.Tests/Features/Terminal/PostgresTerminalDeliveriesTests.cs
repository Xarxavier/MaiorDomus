using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Terminal;

/// <summary>
/// Migration 0.0.12 on real Postgres: the outbox table maps, its checks hold in the database itself, rows go with their
/// user, and the outbox delivers through it (statuses as concurrency tokens included). Runs only against a disposable
/// database named by MAIORDOMUS_TEST_CONNECTION_STRING; every test uses a fresh user.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresTerminalDeliveriesTests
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

    private static Func<MaiordomusDbContext> Opener()
    {
        var value = ConnectionString();
        var options = new DbContextOptionsBuilder<MaiordomusDbContext>()
            .UseNpgsql(value)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;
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

    private static TerminalDelivery Row(Guid user, string status = TerminalDeliveryStatus.Pending, string text = "run tests") => new()
    {
        Id = Guid.CreateVersion7(),
        UserId = user,
        Machine = "desk",
        TabId = "12-1",
        Text = text,
        Status = status,
        NextAttemptAt = DateTimeOffset.UtcNow,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task The_status_and_text_checks_hold_and_rows_go_with_their_user()
    {
        var open = Opener();
        var user = await NewUserAsync(open);

        foreach (var bad in new[] { Row(user, status: "lost"), Row(user, text: "") })
        {
            await using var db = open();
            db.Add(bad);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        await using (var db = open())
        {
            db.Add(Row(user));
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = open())
        {
            await db.Set<User>().Where(u => u.Id == user).ExecuteDeleteAsync(Ct);
            Assert.False(await db.Set<TerminalDelivery>().AnyAsync(d => d.UserId == user, Ct));
        }
    }

    [Fact]
    public async Task Migration_0_0_12_is_applied_and_running_it_again_is_harmless()
    {
        var connectionString = ConnectionString();
        var assembly = typeof(DataBaseInitializer).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".0.0.12.sql", StringComparison.Ordinal));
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

        await using var columns = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'maiordomus' AND table_name = 'terminal_deliveries' AND column_name IN ('uncertain', 'notice_ref', 'text')",
            connection);
        Assert.Equal(3L, (long)(await columns.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task Two_outboxes_racing_on_one_text_send_it_once()
    {
        var open = Opener();
        var user = await NewUserAsync(open);
        await using (var db = open())
        {
            db.Add(Row(user));
            await db.SaveChangesAsync(Ct);
        }

        var services = new ServiceCollection();
        services.AddScoped<Maiordomus.Application.Common.Db.IMaiordomusDb>(_ => open());
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var relay = new FakeAgentRelay();
        relay.Machines[user] = [new MachinePresence("desk", true, DateTimeOffset.UtcNow, "0.4.0", true, [new BridgeTab("12-1", "api", BridgeTabState.Idle, true, true, null)])];
        var outboxes = Enumerable.Range(0, 4).Select(_ => new TerminalOutbox(relay, scopes, TimeProvider.System, NullLogger<TerminalOutbox>.Instance)).ToList();

        // Separate instances share no lock: only the status concurrency token keeps the text from going out twice.
        await Task.WhenAll(outboxes.Select(o => Task.Run(() => o.SweepAsync(Ct), Ct)));
        foreach (var outbox in outboxes)
        {
            await outbox.WhenIdleAsync();
        }

        Assert.Single(relay.Requests, r => r.UserId == user);
        await using var check = open();
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await check.Set<TerminalDelivery>().SingleAsync(d => d.UserId == user, Ct)).Status);
    }

    [Fact]
    public async Task The_outbox_delivers_through_the_table()
    {
        var open = Opener();
        var user = await NewUserAsync(open);
        var services = new ServiceCollection();
        services.AddScoped<Maiordomus.Application.Common.Db.IMaiordomusDb>(_ => open());
        var relay = new FakeAgentRelay();
        relay.Machines[user] = [new MachinePresence("desk", true, DateTimeOffset.UtcNow, "0.4.0", true, [new BridgeTab("12-1", "api", BridgeTabState.Idle, true, true, null)])];
        var outbox = new TerminalOutbox(relay, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
            NullLogger<TerminalOutbox>.Instance);

        var delivery = await outbox.SendNowAsync(user, "desk", "12-1", null, "run tests", Ct);

        Assert.Equal(TerminalDeliveryStatus.Delivered, delivery?.Status);
        Assert.Equal(delivery!.Id.ToString(), Assert.Single(relay.Requests).Command.DeliveryId);
    }
}
