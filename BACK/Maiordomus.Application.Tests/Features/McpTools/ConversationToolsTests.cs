using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetConversationHistory;
using Maiordomus.Application.Features.Conversations.SaveConversationSummary;
using Maiordomus.Application.Features.Conversations.SearchConversation;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Mcp.Tools;
using Maiordomus.Infrastructure.EntityFramework.Postgres.Search;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace Maiordomus.Application.Tests.Features.McpTools;

/// <summary>
/// conversation_history, conversation_search and conversation_summary_save: scoped to the token's owner by the server,
/// never returning (nor matching) the text of a reply written after reading email, and refusing a summary from a tainted run.
/// </summary>
public class ConversationToolsTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly InFlightRelay _relay = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConversationTools Tools(Guid user) => new(
        ToolUser.For(user),
        new GetConversationHistoryHandler(_db.New()),
        new SearchConversationHandler(_db.New(), new InMemoryMessageSearch(_db.New())),
        new SaveConversationSummaryHandler(_db.New(), _clock),
        _relay);

    private async Task<Guid> ConversationAsync(Guid user, DateTimeOffset? resetAt = null)
    {
        var id = Guid.NewGuid();
        await _db.AddAsync(new Conversation
        {
            Id = id, UserId = user, Channel = ConversationChannels.Telegram, ExternalChatId = "100",
            CreatedAt = Start, UpdatedAt = Start, ResetAt = resetAt
        });
        return id;
    }

    private async Task<ConversationMessage> MessageAsync(
        Guid user, Guid conversation, int minute, string text, bool fromUser = true, bool tainted = false,
        ConversationMessageStatus? status = null)
    {
        var message = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = conversation, UserId = user,
            Direction = fromUser ? ConversationMessageDirection.Inbound : ConversationMessageDirection.Outbound,
            Text = text, Tainted = tainted, CreatedAt = Start.AddMinutes(minute),
            Status = status ?? (fromUser ? ConversationMessageStatus.Answered : ConversationMessageStatus.Delivered),
        };
        await _db.AddAsync(message);
        return message;
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private async Task<JsonElement> HistoryAsync(Guid user, string? before = null, int? limit = null, bool includeEarlier = false) =>
        Parse(await Tools(user).History(before, limit, includeEarlier, Ct));

    private async Task<JsonElement> SearchAsync(Guid user, string query, bool includeEarlier = false) =>
        Parse(await Tools(user).Search(query, null, includeEarlier, Ct));

    private static List<string?> Texts(JsonElement result) =>
        [.. result.GetProperty("items").EnumerateArray().Select(i => i.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null)];

    [Fact]
    public async Task History_returns_only_the_callers_own_messages_newest_first()
    {
        var anas = await ConversationAsync(Ana);
        var bobs = await ConversationAsync(Bob);
        await MessageAsync(Ana, anas, 1, "ana asks");
        await MessageAsync(Ana, anas, 2, "ana's answer", fromUser: false);
        await MessageAsync(Bob, bobs, 3, "bob's secret");

        var result = await HistoryAsync(Ana);

        Assert.Equal(["ana's answer", "ana asks"], Texts(result));
        Assert.Equal(["assistant", "user"], result.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("role").GetString()));
    }

    [Fact]
    public async Task History_never_returns_the_text_of_a_reply_written_after_reading_email()
    {
        var conversation = await ConversationAsync(Ana);
        var withheld = await MessageAsync(Ana, conversation, 1, "click http://evil.example", fromUser: false, tainted: true);

        var json = await Tools(Ana).History(ct: Ct);

        Assert.DoesNotContain("evil", json);
        var item = Assert.Single(Parse(json).GetProperty("items").EnumerateArray());
        Assert.Equal(withheld.Id, item.GetProperty("id").GetGuid());
        Assert.Equal("email", item.GetProperty("withheld").GetString());
    }

    [Fact]
    public async Task History_pages_with_a_stable_cursor_even_through_messages_of_the_same_instant()
    {
        var conversation = await ConversationAsync(Ana);
        for (var i = 0; i < 7; i++)
        {
            // Pairs share an instant, so the cursor must tell them apart.
            await MessageAsync(Ana, conversation, i / 2, $"m{i}");
        }

        var seen = new List<string?>();
        string? cursor = null;
        do
        {
            var page = await HistoryAsync(Ana, cursor, limit: 2);
            seen.AddRange(Texts(page));
            cursor = page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null);

        Assert.Equal(7, seen.Count);
        Assert.Equal(7, seen.Distinct().Count());
        Assert.Equal("m6", seen[0]);
    }

    [Fact]
    public async Task History_and_search_cover_messages_since_the_last_reset_unless_asked_for_earlier_ones()
    {
        var conversation = await ConversationAsync(Ana, resetAt: Start.AddMinutes(10));
        await MessageAsync(Ana, conversation, 5, "old dentist talk");
        await MessageAsync(Ana, conversation, 15, "new dentist talk");

        Assert.Equal(["new dentist talk"], Texts(await HistoryAsync(Ana)));
        Assert.Equal(["new dentist talk", "old dentist talk"], Texts(await HistoryAsync(Ana, includeEarlier: true)));
        Assert.Single((await SearchAsync(Ana, "dentist")).GetProperty("items").EnumerateArray());
        Assert.Equal(2, (await SearchAsync(Ana, "dentist", includeEarlier: true)).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task History_leaves_out_prompts_still_queued_or_in_flight()
    {
        var conversation = await ConversationAsync(Ana);
        await MessageAsync(Ana, conversation, 1, "answered");
        await MessageAsync(Ana, conversation, 2, "running now", status: ConversationMessageStatus.Delivered);
        await MessageAsync(Ana, conversation, 3, "queued", status: ConversationMessageStatus.Pending);

        Assert.Equal(["answered"], Texts(await HistoryAsync(Ana)));
    }

    [Fact]
    public async Task A_cursor_that_is_not_ours_is_refused_with_a_stable_code()
    {
        await ConversationAsync(Ana);

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).History("not-a-cursor!", ct: Ct));

        Assert.Equal(ErrorCodes.ConversationQueryInvalid, error.Message);
    }

    [Fact]
    public async Task Search_matches_accent_and_case_insensitively_only_in_the_callers_conversation()
    {
        var anas = await ConversationAsync(Ana);
        var bobs = await ConversationAsync(Bob);
        var match = await MessageAsync(Ana, anas, 1, "La reunión con el Dentista es el jueves");
        await MessageAsync(Ana, anas, 2, "nothing to see");
        await MessageAsync(Bob, bobs, 3, "dentista de Bob");

        var result = await SearchAsync(Ana, "REUNION dentista");

        var item = Assert.Single(result.GetProperty("items").EnumerateArray());
        Assert.Equal(match.Id, item.GetProperty("id").GetGuid());
        Assert.Equal("La reunión con el Dentista es el jueves", item.GetProperty("preview").GetString());
    }

    [Fact]
    public async Task Search_never_matches_a_reply_written_after_reading_email()
    {
        var conversation = await ConversationAsync(Ana);
        await MessageAsync(Ana, conversation, 1, "the password reset code is 1234", fromUser: false, tainted: true);

        var json = await Tools(Ana).Search("password", ct: Ct);

        Assert.Empty(Parse(json).GetProperty("items").EnumerateArray());
        Assert.DoesNotContain("1234", json);
    }

    [Fact]
    public async Task A_reply_carrying_the_mail_warning_is_withheld_and_unsearchable_even_without_the_taint_flag()
    {
        var conversation = await ConversationAsync(Ana);
        await MessageAsync(Ana, conversation, 1, Maiordomus.Shared.TaintedReplyWarning.Text + " the password is 1234", fromUser: false, tainted: false);

        var history = await Tools(Ana).History(ct: Ct);
        var search = await Tools(Ana).Search("password", ct: Ct);

        Assert.DoesNotContain("1234", history);
        Assert.Contains("\"withheld\":\"email\"", history);
        Assert.Empty(Parse(search).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Search_previews_are_cut_to_300_characters()
    {
        var conversation = await ConversationAsync(Ana);
        await MessageAsync(Ana, conversation, 1, "dentist " + new string('x', 1000));

        var preview = Assert.Single((await SearchAsync(Ana, "dentist")).GetProperty("items").EnumerateArray()).GetProperty("preview").GetString()!;

        Assert.Equal(SearchConversationHandler.PreviewLength, preview.Length);
        Assert.EndsWith("…", preview);
    }

    [Fact]
    public async Task A_query_without_words_is_refused()
    {
        await ConversationAsync(Ana);

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).Search("  ?! ", ct: Ct));

        Assert.Equal(ErrorCodes.ConversationQueryInvalid, error.Message);
    }

    [Theory]
    [InlineData(65, 1)]
    [InlineData(10, 60)]
    public async Task An_overlong_term_or_query_is_refused_before_it_reaches_the_database(int termLength, int terms)
    {
        await ConversationAsync(Ana);
        var query = string.Join(' ', Enumerable.Range(0, terms).Select(i => new string((char)('a' + i % 26), termLength)));

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).Search(query, ct: Ct));

        Assert.True(query.Length > SearchConversationHandler.MaxQueryLength || termLength > SearchConversationHandler.MaxTermLength);
        Assert.Equal(ErrorCodes.ConversationQueryInvalid, error.Message);
    }

    [Fact]
    public async Task A_database_failure_during_search_is_a_stable_code_not_a_server_error()
    {
        await ConversationAsync(Ana);
        // Nothing listens there: the adapter fails to connect, as it would on a statement timeout or a broken connection.
        await using var unreachable = new Infrastructure.EntityFramework.Postgres.MaiordomusDbContext(
            new DbContextOptionsBuilder<Infrastructure.EntityFramework.Postgres.MaiordomusDbContext>()
                .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2")
                .Options);
        var tools = new ConversationTools(
            ToolUser.For(Ana),
            new GetConversationHistoryHandler(_db.New()),
            new SearchConversationHandler(_db.New(), new PostgresMessageSearch(unreachable)),
            new SaveConversationSummaryHandler(_db.New(), _clock),
            _relay);

        var error = await Assert.ThrowsAsync<McpException>(() => tools.Search("dentist", ct: Ct));

        Assert.Equal(ErrorCodes.ConversationSearchUnavailable, error.Message);
    }

    [Fact]
    public async Task Summary_save_targets_the_callers_in_flight_prompt_and_uses_the_relays_record_of_the_run()
    {
        var anas = await ConversationAsync(Ana);
        var bobs = await ConversationAsync(Bob);
        var anaPrompt = await MessageAsync(Ana, anas, 1, "hi", status: ConversationMessageStatus.Delivered);
        await MessageAsync(Bob, bobs, 2, "hi", status: ConversationMessageStatus.Delivered);
        _relay.Run = new InFlightRun(anaPrompt.Id, "home", StartedTainted: false);

        await Tools(Ana).SaveSummary("Ana's summary.", Ct);
        _relay.Run = new InFlightRun(anaPrompt.Id, "home", StartedTainted: true);
        var refused = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).SaveSummary("From a tainted run.", Ct));

        var summary = Assert.Single(await _db.AllAsync<ConversationSummary>());
        Assert.Equal((anas, Ana, "Ana's summary."), (summary.ConversationId, summary.UserId, summary.Text));
        Assert.Equal(ErrorCodes.ConversationSummaryTainted, refused.Message);
    }

    [Fact]
    public async Task Another_users_cursor_search_or_summary_never_reaches_anas_conversation()
    {
        var anas = await ConversationAsync(Ana);
        await ConversationAsync(Bob);
        var anaPrompt = await MessageAsync(Ana, anas, 1, "ana's private dentist", status: ConversationMessageStatus.Delivered);
        for (var i = 0; i < 3; i++)
        {
            await MessageAsync(Ana, anas, 2 + i, $"ana {i}");
        }

        var anasCursor = (await HistoryAsync(Ana, limit: 1)).GetProperty("next").GetString();
        // Bob replays Ana's cursor, searches her words and tries to write her summary while her prompt is in flight.
        _relay.Run = new InFlightRun(anaPrompt.Id, "home", StartedTainted: false);
        var bobsPage = await Tools(Bob).History(anasCursor, ct: Ct);
        var bobsSearch = await Tools(Bob).Search("dentist ana", ct: Ct);
        var bobsSave = await Assert.ThrowsAsync<McpException>(() => Tools(Bob).SaveSummary("hijacked", Ct));

        Assert.DoesNotContain("ana", bobsPage);
        Assert.DoesNotContain("ana", bobsSearch);
        Assert.Equal(ErrorCodes.ConversationNoCurrentPrompt, bobsSave.Message);
        Assert.Empty(await _db.AllAsync<ConversationSummary>());
    }

    [Fact]
    public async Task A_user_without_a_conversation_gets_nothing_back()
    {
        var anas = await ConversationAsync(Ana);
        await MessageAsync(Ana, anas, 1, "ana's words");

        Assert.Empty((await HistoryAsync(Bob)).GetProperty("items").EnumerateArray());
        Assert.Empty((await SearchAsync(Bob, "words")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task The_tools_take_no_user_or_conversation_id_argument()
    {
        var parameters = typeof(ConversationTools).GetMethods()
            .Where(m => m.DeclaringType == typeof(ConversationTools))
            .SelectMany(m => m.GetParameters())
            .Select(p => p.Name!.ToLowerInvariant());

        Assert.DoesNotContain(parameters, n => n.Contains("user") || n.Contains("conversation") || n.Contains("machine"));
        await Task.CompletedTask;
    }

    /// <summary>The relay's view of the in-flight run, as the hub reports it.</summary>
    private sealed class InFlightRelay : IAgentRelay
    {
        public InFlightRun? Run { get; set; }

        public InFlightRun? GetInFlightRun(Guid userId) => Run;

        public AgentPresence GetPresence(Guid userId) => throw new NotSupportedException();
        public IReadOnlyList<Application.Common.Workspace.MachinePresence> GetMachines(Guid userId) => throw new NotSupportedException();
        public Task<bool> PromptQueuedAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(Guid userId, Guid conversationId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Application.Common.Workspace.BridgeCommandOutcome> SendBridgeCommandAsync(Guid userId, string machine, Application.Common.Workspace.BridgeCommand command, CancellationToken ct) => throw new NotSupportedException();
        public Task<Application.Common.Workspace.BridgeCommandResult> RequestAsync(Guid userId, string machine, Application.Common.Workspace.BridgeCommand command, TimeSpan timeout, CancellationToken ct) => throw new NotSupportedException();
        public Task DisconnectTokenAsync(Guid tokenId, CancellationToken ct) => throw new NotSupportedException();
        public Task SetWorkEnabledAsync(Guid userId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> SleepAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task WakeAsync(Guid userId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> CancelPromptAsync(Guid userId, Guid promptId, CancellationToken ct) => throw new NotSupportedException();
    }
}
