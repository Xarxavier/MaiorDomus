using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// The user's switches from chat (/workoff, /workon, /sleep, /wake) and what the chat shows when switching
/// conversation: the tab's last reply, or the assistant's.
/// </summary>
public class TelegramSwitchesTests
{
    private const long AnaChat = 100;
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly TelegramWorkspace _workspace;

    public TelegramSwitchesTests()
    {
        _workspace = TelegramUpdateHandlerTests.Workspace(_db, _clock, _telegram, _relay, _background);
        _relay.Machines[Ana] = [TelegramDashboardTests.Desk];
        _relay.Online = true;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TelegramUpdateHandler Handler() =>
        new(
            new ResolveTelegramChatHandler(_db.New()),
            new LinkTelegramChatHandler(_db.New(), _clock),
            new ReceiveInboundMessageHandler(_db.New(), _clock),
            new ResetConversationHandler(_db.New(), _clock),
            _relay,
            _telegram,
            _workspace,
            TelegramUpdateHandlerTests.Terminal(_db, _clock, _telegram, _relay),
            Options.Create(new AppOptions()),
            NullLogger<TelegramUpdateHandler>.Instance);

    private Task LinkAsync() => _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart });

    private Task Send(string text, int messageId = 5) => Handler().HandleAsync(new TelegramIncomingMessage(AnaChat, messageId, text, IsPrivateChat: true), Ct);

    private Task Press(string data) => Handler().HandleCallbackAsync(new TelegramIncomingCallback("cb-1", AnaChat, data, IsPrivateChat: true), Ct);

    private Task<GetSelectionResponse> SelectionAsync() => new GetSelectionHandler(_db.New()).ExecuteAsync(Ct, new GetSelectionRequest(Ana));

    private Task SelectAsync(WorkspaceMode mode, string? machine, string? tab) =>
        new SaveSelectionHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveSelectionRequest(Ana, mode, machine, tab));

    private List<string> Texts => [.. _telegram.Sent.Select(s => s.Text)];

    private string LastReply => _telegram.Sent[^1].Text;

    [Fact]
    public async Task Workoff_stores_the_switch_tells_the_agents_and_goes_back_to_the_assistant()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        await Send("/workoff");

        Assert.Equal(TelegramBotTexts.WorkOff, LastReply);
        Assert.Equal([(Ana, false)], _relay.WorkSwitches);
        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Assistant, "desk", "12-2", WorkEnabled: false), await SelectionAsync());
    }

    [Fact]
    public async Task With_work_off_work_mode_tabs_and_terminal_buttons_are_refused_and_text_goes_to_the_assistant()
    {
        await LinkAsync();
        await Send("/workoff");
        _telegram.Sent.Clear();

        await Send("/work");
        await Send("/tab 2");
        await Press(TelegramCallbacks.SelectTab("12-2"));
        await Press(TelegramCallbacks.GoTo("desk", "12-2"));
        await Press(TelegramCallbacks.Answer("desk", "12-3", "1"));
        await Press(TelegramCallbacks.Work);
        await Send("run the tests", messageId: 6);

        Assert.Equal([TelegramBotTexts.WorkIsOff, TelegramBotTexts.WorkIsOff], Texts);
        Assert.All(_telegram.Answers, a => Assert.Equal(TelegramBotTexts.WorkIsOff, a.Text));
        Assert.Equal(4, _telegram.Answers.Count);
        Assert.Empty(_relay.Commands);
        Assert.Empty(_relay.Requests);
        Assert.Equal(WorkspaceMode.Assistant, (await SelectionAsync()).Mode);
        Assert.Equal([Ana], _relay.Queued);
    }

    [Fact]
    public async Task Workon_turns_work_back_on()
    {
        await LinkAsync();
        await Send("/workoff");

        await Send("/workon");
        await Send("/work");

        Assert.Equal([(Ana, false), (Ana, true)], _relay.WorkSwitches);
        Assert.Equal(TelegramBotTexts.WorkOn, Texts[^2]);
        Assert.True((await SelectionAsync()).WorkOn);
        Assert.Equal(WorkspaceMode.Work, (await SelectionAsync()).Mode);
    }

    [Fact]
    public async Task Sleep_stores_it_disconnects_the_agents_and_messages_are_not_queued_until_wake()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        await Send("/sleep");
        await Send("are you there?", messageId: 6);
        await Send("/workon", messageId: 7);
        await Send("/tab 1", messageId: 8);

        Assert.Equal([Ana], _relay.Slept);
        Assert.Equal([TelegramBotTexts.Sleeping, TelegramBotTexts.Asleep, TelegramBotTexts.Asleep, TelegramBotTexts.Asleep], Texts);
        Assert.Empty(_relay.WorkSwitches);
        Assert.Empty(_relay.Queued);
        Assert.Empty(_relay.Commands);
        Assert.Empty(_relay.WorkSwitches);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
        var asleep = await SelectionAsync();
        Assert.True(asleep.Asleep);
        Assert.Equal(WorkspaceMode.Assistant, asleep.Mode);
    }

    [Fact]
    public async Task Wake_says_the_pc_reconnects_soon_and_messages_are_queued_again()
    {
        await LinkAsync();
        await Send("/sleep");

        await Send("/wake", messageId: 6);
        await Send("/wake", messageId: 7);
        await Send("hello again", messageId: 8);

        Assert.Equal(TelegramBotTexts.Waking, Texts[1]);
        Assert.Equal([Ana, Ana], _relay.Woken);
        Assert.Equal(TelegramBotTexts.AlreadyAwake, Texts[2]);
        Assert.False((await SelectionAsync()).Asleep);
        Assert.Equal([Ana], _relay.Queued);
    }

    [Fact]
    public async Task While_asleep_buttons_are_answered_with_the_asleep_text_and_do_nothing()
    {
        await LinkAsync();
        await Send("/sleep");

        await Press(TelegramCallbacks.Work);
        await Press(TelegramCallbacks.GoTo("desk", "12-2"));

        Assert.All(_telegram.Answers, a => Assert.Equal(TelegramBotTexts.Asleep, a.Text));
        Assert.Equal(WorkspaceMode.Assistant, (await SelectionAsync()).Mode);
        Assert.Empty(_relay.Requests);
    }

    [Fact]
    public async Task Status_and_help_answer_while_asleep_and_status_shows_the_switches()
    {
        await LinkAsync();
        await Send("/workoff");
        await Send("/status");
        var workOff = LastReply;

        await Send("/sleep");
        await Send("/status");
        var asleep = LastReply;
        await Send("/help");

        Assert.StartsWith("🔌 Work is off", workOff);
        Assert.StartsWith("😴 The assistant is asleep", asleep);
        Assert.Equal(TelegramBotTexts.Help, LastReply);
        Assert.Contains("/workoff", TelegramBotTexts.Help);
        Assert.Contains("/wake", TelegramBotTexts.Help);
    }

    [Fact]
    public async Task Selecting_a_tab_posts_its_last_reply_after_the_confirmation()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", null);
        _relay.Results[BridgeCommandKind.LastReply] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Text: "All 42 tests pass.");

        await Send("/tab 2");
        await _background.WhenIdleAsync();

        Assert.Equal(["Tab: web on desk.", "💬 Last reply in web:\nAll 42 tests pass."], Texts);
        var request = Assert.Single(_relay.Requests);
        Assert.Equal((Ana, "desk", BridgeCommand.LastReply("12-2")), (request.UserId, request.Machine, request.Command));
    }

    [Fact]
    public async Task A_long_last_reply_keeps_its_end_and_fits_one_message()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", null);
        var text = "beginning " + new string('x', 6000) + " the end";
        _relay.Results[BridgeCommandKind.LastReply] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Text: text);

        await Send("/tab 2");
        await _background.WhenIdleAsync();

        var posted = Texts[1];
        Assert.Equal(TelegramText.MaxLength, posted.Length);
        Assert.StartsWith("💬 Last reply in web:\n" + TelegramText.CutMarker, posted);
        Assert.EndsWith("x the end", posted);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "   ")]
    public async Task Without_a_last_reply_nothing_more_is_posted(bool ok, string? text)
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", null);
        _relay.Results[BridgeCommandKind.LastReply] = ok
            ? new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Text: text)
            : BridgeCommandResult.Failed("timeout");

        await Send("/tab 2");
        await _background.WhenIdleAsync();

        Assert.Equal(["Tab: web on desk."], Texts);
    }

    [Fact]
    public async Task The_go_to_button_posts_the_tabs_last_reply_after_answering()
    {
        await LinkAsync();
        _relay.Results[BridgeCommandKind.LastReply] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Text: "Done.");

        await Press(TelegramCallbacks.GoTo("desk", "12-3"));
        await _background.WhenIdleAsync();

        Assert.Equal("🛠️ Work mode: infra on desk.", Assert.Single(_telegram.Answers).Text);
        Assert.Equal(["💬 Last reply in infra:\nDone."], Texts);
    }

    [Fact]
    public async Task Home_from_work_mode_posts_the_assistants_last_reply_since_the_last_new()
    {
        await LinkAsync();
        var conversation = Guid.NewGuid();
        await _db.AddAsync(
            new Conversation
            {
                Id = conversation, UserId = Ana, Channel = ConversationChannels.Telegram, ExternalChatId = "100",
                CreatedAt = TestClock.DefaultStart, UpdatedAt = TestClock.DefaultStart,
            },
            new ConversationMessage
            {
                Id = Guid.NewGuid(), ConversationId = conversation, UserId = Ana, Direction = ConversationMessageDirection.Outbound,
                Text = "older", Status = ConversationMessageStatus.Answered, CreatedAt = TestClock.DefaultStart,
            },
            new ConversationMessage
            {
                Id = Guid.NewGuid(), ConversationId = conversation, UserId = Ana, Direction = ConversationMessageDirection.Outbound,
                Text = "You spent 12 EUR today.", Status = ConversationMessageStatus.Answered, CreatedAt = TestClock.DefaultStart.AddMinutes(1),
            },
            new ConversationMessage
            {
                Id = Guid.NewGuid(), ConversationId = conversation, UserId = Ana, Direction = ConversationMessageDirection.Inbound,
                Text = "newer question", Status = ConversationMessageStatus.Answered, CreatedAt = TestClock.DefaultStart.AddMinutes(2),
            });
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        await Send("/home");
        await Send("/home", messageId: 6);

        Assert.Equal([TelegramBotTexts.AssistantMode, "💬 Last assistant reply:\nYou spent 12 EUR today.", TelegramBotTexts.AssistantMode], Texts);
    }

    [Fact]
    public async Task Home_without_an_assistant_reply_posts_nothing_more()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        await Send("/home");

        Assert.Equal([TelegramBotTexts.AssistantMode], Texts);
    }

    [Fact]
    public async Task Sleep_says_which_messages_in_progress_or_waiting_were_cancelled()
    {
        await LinkAsync();
        _relay.CancelledOnSleep = 1;
        await Send("/sleep");
        await Send("/wake", messageId: 6);
        _relay.CancelledOnSleep = 3;

        await Send("/sleep", messageId: 7);

        Assert.Equal(TelegramBotTexts.Sleeping + "\n" + TelegramBotTexts.PromptsCancelled(1), Texts[0]);
        Assert.Contains("cancelled by /sleep", Texts[0]);
        Assert.Equal(TelegramBotTexts.Sleeping + "\n" + TelegramBotTexts.PromptsCancelled(3), Texts[^1]);
        Assert.StartsWith("⏹ 3 messages", TelegramBotTexts.PromptsCancelled(3));
    }
}
