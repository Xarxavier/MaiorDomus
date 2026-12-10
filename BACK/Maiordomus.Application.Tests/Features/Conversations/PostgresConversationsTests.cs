using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.BuildConversationContext;
using Maiordomus.Application.Features.Conversations.GetConversationHistory;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Conversations.SaveConversationSummary;
using Maiordomus.Application.Features.Conversations.SearchConversation;
using Maiordomus.Application.Features.Memory.GetContext;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.EntityFramework.Postgres;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Migrations;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Conversations;

/// <summary>
/// The SQL half of server-owned conversations (migration 0.0.14): session rows and summaries written through EF in the order
/// the foreign keys need, the message search on its expression indexes (accents, short terms, taint, tenancy), history
/// paging, and retention (rows go with the user). Runs only against a disposable database named by
/// MAIORDOMUS_TEST_CONNECTION_STRING; every test uses fresh users.
/// </summary>
[Trait("Category", "Sql")]
public class PostgresConversationsTests
{
    private const string ConnectionStringVariable = "MAIORDOMUS_TEST_CONNECTION_STRING";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TestClock _clock = new(DateTimeOffset.UtcNow);
    private int _messages;

    private static string ConnectionString()
    {
        var value = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(value), $"{ConnectionStringVariable} is not set.");
        new DataBaseInitializer(value!, NullLogger<DataBaseInitializer>.Instance).Initialize();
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

    /// <summary>One answered turn of <paramref name="user"/> on <paramref name="machine"/>; returns the prompt as sent.</summary>
    private async Task<PendingPrompt> TurnAsync(string cs, Guid user, string machine, string text, string answer, bool tainted = false)
    {
        var prompt = await PromptAsync(cs, user, machine, text);
        await using var db = Open(cs);
        await new RecordAgentReplyHandler(db, _clock).ExecuteAsync(Ct, new RecordAgentReplyRequest(user, prompt.Id, answer, $"s-{machine}", tainted, machine));
        _clock.Advance(TimeSpan.FromSeconds(1));
        return prompt;
    }

    private async Task<PendingPrompt> PromptAsync(string cs, Guid user, string machine, string text)
    {
        await using (var db = Open(cs))
        {
            await new ReceiveInboundMessageHandler(db, _clock)
                .ExecuteAsync(Ct, new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, "100", $"100:{++_messages}", text));
        }

        _clock.Advance(TimeSpan.FromSeconds(1));
        await using var claim = Open(cs);
        var next = await new GetNextPendingPromptHandler(claim, _clock, new BuildConversationContextHandler(claim, new GetContextHandler(claim)))
            .ExecuteAsync(Ct, new GetNextPendingPromptRequest(user, false, machine, WantsContext: true));
        _clock.Advance(TimeSpan.FromSeconds(1));
        return next.Prompt!;
    }

    private static async Task<List<string>> SearchAsync(string cs, Guid user, string query, bool includeEarlier = false)
    {
        await using var db = Open(cs);
        var result = await new SearchConversationHandler(db, new PostgresMessageSearch(db))
            .ExecuteAsync(Ct, new SearchConversationRequest(user, query, IncludeEarlier: includeEarlier));
        return [.. result.Items.Select(i => i.Preview)];
    }

    [Fact]
    public async Task Sessions_summaries_and_tainted_replies_are_stored_and_read_back_on_postgres()
    {
        var cs = ConnectionString();
        var ana = await NewUserAsync(cs);
        await TurnAsync(cs, ana, "home", "read my mail", "the mail says wire money", tainted: true);
        var onLaptop = await PromptAsync(cs, ana, "laptop", "and now?");
        await using (var db = Open(cs))
        {
            await new SaveConversationSummaryHandler(db, _clock)
                .ExecuteAsync(Ct, new SaveConversationSummaryRequest(ana, "Mail was read at home.", new(onLaptop.Id, "laptop", false)));
        }

        await using var check = Open(cs);
        var sessions = await check.Set<ConversationSession>().Where(s => s.UserId == ana).ToListAsync(Ct);
        Assert.Equal(("home", true), (Assert.Single(sessions).Machine, sessions[0].Tainted));
        Assert.Null(onLaptop.SessionId);
        Assert.DoesNotContain("wire money", onLaptop.Context);
        Assert.Contains("withheld=\"email\"", onLaptop.Context);
        Assert.Equal("Mail was read at home.", (await check.Set<ConversationSummary>().SingleAsync(s => s.UserId == ana, Ct)).Text);
    }

    [Fact]
    public async Task Message_search_ignores_accents_and_case_finds_short_terms_and_never_tainted_or_foreign_rows()
    {
        var cs = ConnectionString();
        var ana = await NewUserAsync(cs);
        var bob = await NewUserAsync(cs);
        await TurnAsync(cs, ana, "home", "La Reunión del lunes", "anotado: reunion el lunes a las 9");
        await TurnAsync(cs, ana, "home", "lee el correo", "el correo dice que la reunión se cancela", tainted: true);
        await TurnAsync(cs, bob, "home", "reunion de bob", "ok");

        var hits = await SearchAsync(cs, ana, "REUNION");
        var shortTerm = await SearchAsync(cs, ana, "9");

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.DoesNotContain("cancela", h));
        Assert.DoesNotContain(hits, h => h.Contains("bob", StringComparison.Ordinal));
        Assert.Equal(["anotado: reunion el lunes a las 9"], shortTerm);
    }

    [Fact]
    public async Task The_search_time_limit_applies_to_its_own_transaction_only()
    {
        var cs = ConnectionString();
        var ana = await NewUserAsync(cs);
        await TurnAsync(cs, ana, "home", "dentist", "ok");
        await using var db = Open(cs);
        await db.Database.OpenConnectionAsync(Ct);
        var conversation = await db.Set<Conversation>().SingleAsync(c => c.UserId == ana, Ct);

        var hits = await new PostgresMessageSearch(db).SearchAsync(Ct, new Application.Common.Abstractions.MessageSearchQuery(ana, conversation.Id, ["dentist"], null, 10));
        var after = await db.Database.SqlQueryRaw<string>("SELECT current_setting('statement_timeout') AS \"Value\"").SingleAsync(Ct);

        Assert.Single(hits);
        Assert.Equal("0", after);
    }

    [Fact]
    public async Task Search_and_history_respect_the_reset_unless_asked_for_earlier_messages_and_page_stably()
    {
        var cs = ConnectionString();
        var ana = await NewUserAsync(cs);
        await TurnAsync(cs, ana, "home", "old dentist", "ok");
        await using (var db = Open(cs))
        {
            await new ResetConversationHandler(db, _clock).ExecuteAsync(Ct, new ResetConversationRequest(ana, ConversationChannels.Telegram));
        }

        _clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 3; i++)
        {
            await TurnAsync(cs, ana, "home", $"new dentist {i}", $"reply {i}");
        }

        Assert.Equal(3, (await SearchAsync(cs, ana, "dentist")).Count);
        Assert.Equal(4, (await SearchAsync(cs, ana, "dentist", includeEarlier: true)).Count);

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            await using var db = Open(cs);
            var page = await new GetConversationHistoryHandler(db).ExecuteAsync(Ct, new GetConversationHistoryRequest(ana, cursor, 4, IncludeEarlier: true));
            seen.AddRange(page.Items.Select(i => i.Id));
            cursor = page.Next;
        }
        while (cursor is not null);

        Assert.Equal(8, seen.Count);
        Assert.Equal(8, seen.Distinct().Count());
    }

    [Fact]
    public async Task Sessions_and_summaries_are_deleted_with_their_user()
    {
        var cs = ConnectionString();
        var ana = await NewUserAsync(cs);
        var prompt = await TurnAsync(cs, ana, "home", "hi", "hello");
        await PromptAsync(cs, ana, "home", "summarize");
        await using (var db = Open(cs))
        {
            await new SaveConversationSummaryHandler(db, _clock).ExecuteAsync(Ct, new SaveConversationSummaryRequest(ana, "Hello."));
        }

        await using (var db = Open(cs))
        {
            await db.Set<User>().Where(u => u.Id == ana).ExecuteDeleteAsync(Ct);
        }

        await using var check = Open(cs);
        Assert.False(await check.Set<ConversationSession>().AnyAsync(s => s.UserId == ana, Ct));
        Assert.False(await check.Set<ConversationSummary>().AnyAsync(s => s.UserId == ana, Ct));
        Assert.False(await check.Set<ConversationMessage>().AnyAsync(m => m.Id == prompt.Id, Ct));
    }
}
