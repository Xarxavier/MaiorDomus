using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Memory.SaveObservation;
using Maiordomus.Application.Features.Memory.SearchObservations;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Memory;

/// <summary>
/// The SQL half of memory search (migration 0.0.4, tsvector, unaccent, trigram fallback, rank boosts).
/// Runs only against a disposable database named by MAIORDOMUS_TEST_CONNECTION_STRING; every test uses
/// fresh users, so reruns on the same database do not interfere.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresObservationSearchTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"{ConnectionStringVariable} is not set.");
        return value!;
    }

    private static MaiordomusDbContext Open(string connectionString) =>
        new(new DbContextOptionsBuilder<MaiordomusDbContext>()
            .UseNpgsql(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options);

    private static async Task<Guid> NewUserAsync(string connectionString)
    {
        var id = Guid.NewGuid();
        await using var db = Open(connectionString);
        db.Add(new User { Id = id, Email = $"{id:N}@example.com", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return id;
    }

    private async Task<Guid> SaveAsync(string connectionString, Guid user, string title, string content, string type = "fact", string? topicKey = null)
    {
        await using var db = Open(connectionString);
        return (await new SaveObservationHandler(db, _clock).ExecuteAsync(Ct, new SaveObservationRequest(user, type, title, content, topicKey))).Id;
    }

    private async Task<List<Guid>> SearchAsync(string connectionString, Guid user, string query, string? type = null)
    {
        await using var db = Open(connectionString);
        var result = await new SearchObservationsHandler(new PostgresObservationSearch(db), _clock)
            .ExecuteAsync(Ct, new SearchObservationsRequest(user, query, type));
        return result.Items.Select(i => i.Id).ToList();
    }

    [Fact]
    public async Task Search_uses_weights_accents_prefixes_short_terms_types_and_tenancy()
    {
        var cs = ConnectionString();
        new DataBaseInitializer(cs, NullLogger<DataBaseInitializer>.Instance).Initialize();
        var ana = await NewUserAsync(cs);
        var bob = await NewUserAsync(cs);

        var inContent = await SaveAsync(cs, ana, "Shopping", "Buy oat milk");
        var inTitle = await SaveAsync(cs, ana, "Milk brand", "Blue carton", "preference");
        var accented = await SaveAsync(cs, ana, "Café", "Cortado por la mañana");
        var shortTerm = await SaveAsync(cs, ana, "Plan", "Go to the TV shop");
        var bobs = await SaveAsync(cs, bob, "Milk", "Bob's milk");

        Assert.Equal([inTitle, inContent], await SearchAsync(cs, ana, "milk"));
        Assert.Equal([inTitle, inContent], await SearchAsync(cs, ana, "mil"));
        Assert.Equal([accented], await SearchAsync(cs, ana, "cafe manana"));
        Assert.Equal([shortTerm], await SearchAsync(cs, ana, "tv"));
        Assert.Equal([inTitle], await SearchAsync(cs, ana, "milk", "preference"));
        Assert.Equal([bobs], await SearchAsync(cs, bob, "milk"));
    }

    [Fact]
    public async Task The_database_keeps_one_live_row_per_topic_key()
    {
        var cs = ConnectionString();
        new DataBaseInitializer(cs, NullLogger<DataBaseInitializer>.Instance).Initialize();
        var ana = await NewUserAsync(cs);
        var first = await SaveAsync(cs, ana, "Budget", "300", "finance", "finance/budget");
        var second = await SaveAsync(cs, ana, "Budget", "350", "finance", "finance/budget");

        await using var db = Open(cs);
        Assert.Equal(first, second);
        Assert.Equal(1, await db.Set<ObservationVersion>().CountAsync(v => v.ObservationId == first, Ct));
        db.Add(new Observation
        {
            Id = Guid.NewGuid(), UserId = ana, Type = "finance", Title = "Twin", Content = "x", TopicKey = "finance/budget",
            NormalizedHash = "h", LastSeenAt = _clock.GetUtcNow(), CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }
}
