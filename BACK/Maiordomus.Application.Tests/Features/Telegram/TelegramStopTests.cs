using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>The Stop button of the "Thinking…" draft stops the indicator and asks the agent to cancel the prompt.</summary>
public class TelegramStopTests
{
    private const long AnaChat = 100;
    private const long Stranger = 999;
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly TelegramWorkingIndicator _indicator;

    public TelegramStopTests()
    {
        _indicator = new TelegramWorkingIndicator(_telegram, Scopes(_db, _time), _time, _background, NullLogger<TelegramWorkingIndicator>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TelegramUpdateHandler Handler() =>
        new(
            new ResolveTelegramChatHandler(_db.New()),
            new LinkTelegramChatHandler(_db.New(), _time),
            new ReceiveInboundMessageHandler(_db.New(), _time),
            new ResetConversationHandler(_db.New(), _time),
            _relay,
            _telegram,
            TelegramUpdateHandlerTests.Workspace(_db, _time, _telegram, _relay),
            TelegramUpdateHandlerTests.Terminal(_db, _time, _telegram, _relay),
            Options.Create(new AppOptions { PublicBaseUrl = "https://maiordomus.example.com" }),
            NullLogger<TelegramUpdateHandler>.Instance,
            working: _indicator);

    private async Task<Guid> RunningPromptAsync(long chat = AnaChat, Guid? user = null)
    {
        var message = new ConversationMessage
        {
            Id = Guid.NewGuid(), ConversationId = Guid.NewGuid(), UserId = user ?? Ana, Direction = ConversationMessageDirection.Inbound,
            Text = "hi", Status = ConversationMessageStatus.Delivered, CreatedAt = _time.GetUtcNow(), DeliveredAt = _time.GetUtcNow(),
        };
        await _db.AddAsync(message);
        _indicator.Start(user ?? Ana, chat, message.Id, canStop: true);
        Assert.True(await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        return message.Id;
    }

    private Task LinkAsync(long chat, Guid user) =>
        _db.AddAsync(new TelegramLink { UserId = user, ChatId = chat, LinkedAt = TestClock.DefaultStart });

    private Task StopPressedAsync(long chat, long draftId, bool isPrivate = true) =>
        Handler().HandleGenerationStoppedAsync(new TelegramGenerationStopped(chat, null, draftId, isPrivate), Ct);

    private async Task<bool> RefreshAsync()
    {
        for (var waited = TimeSpan.Zero; waited <= TelegramWorkingIndicator.DraftRefresh * 2; waited += TimeSpan.FromSeconds(1))
        {
            if (await _telegram.IndicatorCalls.WaitAsync(TimeSpan.FromMilliseconds(50), Ct))
            {
                return true;
            }

            _time.Advance(TimeSpan.FromSeconds(1));
        }

        return false;
    }

    [Fact]
    public async Task Stop_on_the_running_draft_stops_the_indicator_and_cancels_the_prompt()
    {
        await LinkAsync(AnaChat, Ana);
        var prompt = await RunningPromptAsync();

        await StopPressedAsync(AnaChat, TelegramWorkingIndicator.DraftId(prompt));

        Assert.Equal([(Ana, prompt)], _relay.Cancels);
        Assert.Null(_indicator.FindByDraft(AnaChat, TelegramWorkingIndicator.DraftId(prompt)));
        Assert.False(await RefreshAsync());
        Assert.Single(_telegram.Drafts);
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public async Task The_cancel_is_asked_before_the_indicator_stops()
    {
        await LinkAsync(AnaChat, Ana);
        var prompt = await RunningPromptAsync();
        var draftId = TelegramWorkingIndicator.DraftId(prompt);
        (Guid, Guid)? runningAtCancel = null;
        _relay.OnCancel = () => runningAtCancel = _indicator.FindByDraft(AnaChat, draftId);

        await StopPressedAsync(AnaChat, draftId);

        Assert.Equal((Ana, prompt), runningAtCancel);
        Assert.Null(_indicator.FindByDraft(AnaChat, draftId));
    }

    [Fact]
    public async Task Stop_still_ends_the_indicator_when_the_agent_cannot_cancel()
    {
        await LinkAsync(AnaChat, Ana);
        var prompt = await RunningPromptAsync();
        _relay.CancelResult = false;

        await StopPressedAsync(AnaChat, TelegramWorkingIndicator.DraftId(prompt));

        Assert.Equal([(Ana, prompt)], _relay.Cancels);
        Assert.Null(_indicator.FindByDraft(AnaChat, TelegramWorkingIndicator.DraftId(prompt)));
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public async Task Stop_on_another_draft_is_ignored()
    {
        await LinkAsync(AnaChat, Ana);
        var prompt = await RunningPromptAsync();

        await StopPressedAsync(AnaChat, TelegramWorkingIndicator.DraftId(prompt) + 1);
        await StopPressedAsync(AnaChat, long.MaxValue);

        Assert.Empty(_relay.Cancels);
        Assert.Equal((Ana, prompt), _indicator.FindByDraft(AnaChat, TelegramWorkingIndicator.DraftId(prompt)));
        Assert.True(await RefreshAsync());
        Assert.Empty(_telegram.Sent);
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Stop_from_a_chat_that_is_not_linked_or_not_private_is_ignored()
    {
        var prompt = await RunningPromptAsync(Stranger);

        await StopPressedAsync(Stranger, TelegramWorkingIndicator.DraftId(prompt));
        await LinkAsync(Stranger, Ana);
        await StopPressedAsync(Stranger, TelegramWorkingIndicator.DraftId(prompt), isPrivate: false);

        Assert.Empty(_relay.Cancels);
        Assert.NotNull(_indicator.FindByDraft(Stranger, TelegramWorkingIndicator.DraftId(prompt)));
        Assert.Empty(_telegram.Sent);
        await _indicator.StopAsync(Stranger);
    }

    [Fact]
    public async Task Stop_on_an_indicator_of_another_user_is_ignored()
    {
        await LinkAsync(AnaChat, Ana);
        var prompt = await RunningPromptAsync(user: Guid.NewGuid());

        await StopPressedAsync(AnaChat, TelegramWorkingIndicator.DraftId(prompt));

        Assert.Empty(_relay.Cancels);
        Assert.NotNull(_indicator.FindByDraft(AnaChat, TelegramWorkingIndicator.DraftId(prompt)));
        await _indicator.StopAsync(AnaChat);
    }

    [Fact]
    public async Task Without_a_working_indicator_stop_is_ignored()
    {
        await LinkAsync(AnaChat, Ana);
        var handler = new TelegramUpdateHandler(
            new ResolveTelegramChatHandler(_db.New()),
            new LinkTelegramChatHandler(_db.New(), _time),
            new ReceiveInboundMessageHandler(_db.New(), _time),
            new ResetConversationHandler(_db.New(), _time),
            _relay,
            _telegram,
            TelegramUpdateHandlerTests.Workspace(_db, _time, _telegram, _relay),
            TelegramUpdateHandlerTests.Terminal(_db, _time, _telegram, _relay),
            Options.Create(new AppOptions()),
            NullLogger<TelegramUpdateHandler>.Instance);

        await handler.HandleGenerationStoppedAsync(new TelegramGenerationStopped(AnaChat, null, 5, true), Ct);

        Assert.Empty(_relay.Cancels);
        Assert.Empty(_telegram.Sent);
    }
}
