using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramChannelTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TelegramUpdateHandlerTests.FakeTelegramApi _telegram = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TelegramChatChannel Channel() => new(_telegram, NullLogger<TelegramChatChannel>.Instance);

    [Fact]
    public async Task Sends_long_replies_in_chunks_to_the_chat()
    {
        var text = new string('x', TelegramText.MaxLength + 1);

        var sent = await Channel().SendAsync("100", text, Ct);

        Assert.True(sent);
        Assert.Equal("telegram", Channel().Name);
        Assert.Equal([(100L, new string('x', TelegramText.MaxLength)), (100L, "x")], _telegram.Sent);
    }

    [Fact]
    public async Task Show_working_starts_the_indicator_on_the_chat_and_stop_working_ends_it()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.DefaultStart);
        var background = new TelegramBackgroundWork();
        var indicator = new TelegramWorkingIndicator(_telegram, TelegramUpdateHandlerTests.Scopes(_db, time), time, background,
            NullLogger<TelegramWorkingIndicator>.Instance);
        var channel = new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance, working: indicator);
        var prompt = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), UserId = Ana, Direction = ConversationMessageDirection.Inbound,
            Text = "hi", Status = ConversationMessageStatus.Delivered, CreatedAt = TestClock.DefaultStart,
        };
        await _db.AddAsync(prompt);

        await channel.ShowWorkingAsync(Ana, prompt.Id, "100", canStop: true, Ct);
        Assert.True(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await channel.StopWorkingAsync("100", prompt.Id, Ct);
        await background.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var draft = Assert.Single(_telegram.Drafts);
        Assert.Equal(100L, draft.ChatId);
        Assert.True(draft.CanStop);
    }

    [Fact]
    public async Task Show_progress_puts_the_label_on_the_chats_indicator_of_that_prompt()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.DefaultStart);
        var background = new TelegramBackgroundWork();
        var indicator = new TelegramWorkingIndicator(_telegram, TelegramUpdateHandlerTests.Scopes(_db, time), time, background,
            NullLogger<TelegramWorkingIndicator>.Instance);
        var channel = new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance, working: indicator);
        var prompt = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), UserId = Ana, Direction = ConversationMessageDirection.Inbound,
            Text = "hi", Status = ConversationMessageStatus.Delivered, CreatedAt = TestClock.DefaultStart,
        };
        await _db.AddAsync(prompt);
        await channel.ShowWorkingAsync(Ana, prompt.Id, "100", canStop: false, Ct);
        Assert.True(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        time.Advance(TelegramWorkingIndicator.ProgressThrottle);
        await channel.ShowProgressAsync("100", prompt.Id, "🧠 Looking through memory…", Ct);
        await channel.ShowProgressAsync("not-a-chat", prompt.Id, "🔧 Working…", Ct);
        Assert.True(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        await channel.StopWorkingAsync("100", prompt.Id, Ct);
        await background.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal([(string.Empty, false), ("🧠 Looking through memory… · 0:02", false)], _telegram.Drafts.Select(d => (d.Text, d.CanStop)));
    }

    [Fact]
    public async Task Working_calls_on_a_malformed_chat_or_without_an_indicator_do_nothing()
    {
        await Channel().ShowWorkingAsync(Ana, Guid.NewGuid(), "100", canStop: true, Ct);
        await Channel().ShowProgressAsync("100", Guid.NewGuid(), "🔧 Working…", Ct);
        await Channel().StopWorkingAsync("100", Guid.NewGuid(), Ct);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.DefaultStart);
        var background = new TelegramBackgroundWork();
        var indicator = new TelegramWorkingIndicator(_telegram, TelegramUpdateHandlerTests.Scopes(_db, time), time, background,
            NullLogger<TelegramWorkingIndicator>.Instance);
        var channel = new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance, working: indicator);

        await channel.ShowWorkingAsync(Ana, Guid.NewGuid(), "not-a-chat", canStop: true, Ct);
        await channel.StopWorkingAsync("not-a-chat", Guid.NewGuid(), Ct);
        await background.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Empty(_telegram.Drafts);
        Assert.Empty(_telegram.Typing);
    }

    [Fact]
    public async Task A_chat_id_that_is_not_a_Telegram_id_is_refused()
    {
        Assert.False(await Channel().SendAsync("not-a-chat", "hi", Ct));
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public async Task Reacts_on_the_message_its_channel_message_id_names()
    {
        Assert.True(await Channel().ReactAsync("100", "100:42", "👍", Ct));
        Assert.True(await Channel().ReactAsync("-100", "-100:7", "❤", Ct));

        Assert.Equal([(100L, 42, "👍"), (-100L, 7, "❤")], _telegram.Reactions);
    }

    [Theory]
    [InlineData("100", "42")]
    [InlineData("100", "200:42")]
    [InlineData("100", "100:")]
    [InlineData("100", "100:x")]
    [InlineData("chat", "chat:42")]
    public async Task A_malformed_or_foreign_message_id_is_refused(string chatId, string messageId)
    {
        Assert.False(await Channel().ReactAsync(chatId, messageId, "👍", Ct));
        Assert.Empty(_telegram.Reactions);
    }

    [Fact]
    public async Task A_Bot_API_failure_is_reported_as_not_reacted()
    {
        _telegram.ReactionFailure = new InvalidOperationException("REACTION_INVALID");

        Assert.False(await Channel().ReactAsync("100", "100:42", "👍", Ct));
    }

    [Fact]
    public async Task The_notifier_pushes_to_the_linked_chat_and_reports_unlinked_users()
    {
        await _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = 100, LinkedAt = TestClock.DefaultStart });
        var services = new ServiceCollection()
            .AddScoped<IMaiordomusDb>(_ => _db.New())
            .AddScoped<IGetTelegramChatHandler, GetTelegramChatHandler>()
            .BuildServiceProvider();
        var notifier = new TelegramUserNotifier(services.GetRequiredService<IServiceScopeFactory>(), Channel());

        Assert.True(await notifier.NotifyAsync(Ana, "reminder", Ct));
        Assert.False(await notifier.NotifyAsync(Bob, "reminder", Ct));

        Assert.Equal([(100L, "reminder")], _telegram.Sent);
    }

    [Fact]
    public async Task Without_a_bot_token_nobody_can_be_notified()
    {
        Assert.False(await new DisabledUserNotifier().NotifyAsync(Ana, "reminder", Ct));
    }
}
