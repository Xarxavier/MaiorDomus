using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Workspace;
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

/// <summary>Modes, machine and tab selection, and Work-mode relaying through commands and buttons.</summary>
public class TelegramWorkModeTests
{
    private const long AnaChat = 100;
    private const long BobChat = 200;
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly MachinePresence BobsBox = new("bobsbox", true, TestClock.DefaultStart, null, true,
        [new BridgeTab("99-1", "secret", BridgeTabState.Idle, false, true, null)]);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramWorkspace _workspace;

    public TelegramWorkModeTests()
    {
        _workspace = TelegramUpdateHandlerTests.Workspace(_db, _clock, _telegram, _relay);
        _relay.Machines[Ana] = [TelegramDashboardTests.Desk, TelegramDashboardTests.Laptop];
        _relay.Machines[Bob] = [BobsBox];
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

    private async Task LinkAsync()
    {
        await _db.AddAsync(
            new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart },
            new TelegramLink { UserId = Bob, ChatId = BobChat, LinkedAt = TestClock.DefaultStart });
    }

    /// <summary>Handles the message, then waits for the delivery outbox to type whatever it accepted.</summary>
    private async Task Send(string text, long chat = AnaChat)
    {
        await Handler().HandleAsync(new TelegramIncomingMessage(chat, 5, text, IsPrivateChat: true), Ct);
        await _workspace.Outbox.WhenIdleAsync();
    }

    private Task Press(string data, long chat = AnaChat, bool isPrivate = true) =>
        Handler().HandleCallbackAsync(new TelegramIncomingCallback("cb-1", chat, data, isPrivate), Ct);

    private Task<GetSelectionResponse> SelectionAsync(Guid user = default) =>
        new GetSelectionHandler(_db.New()).ExecuteAsync(Ct, new GetSelectionRequest(user == default ? Ana : user));

    private Task SelectAsync(WorkspaceMode mode, string? machine, string? tab) =>
        new SaveSelectionHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveSelectionRequest(Ana, mode, machine, tab));

    private string LastReply => _telegram.Sent[^1].Text;

    [Fact]
    public async Task Work_mode_is_refused_when_no_terminal_is_online()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [TelegramDashboardTests.Laptop];

        await Send("/work");

        Assert.Equal(TelegramBotTexts.WorkUnavailable, LastReply);
        Assert.Equal(WorkspaceMode.Assistant, (await SelectionAsync()).Mode);
    }

    [Fact]
    public async Task Work_then_home_switch_modes_and_are_persisted()
    {
        await LinkAsync();

        await Send("/work");
        var work = await SelectionAsync();
        await Send("/home");

        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Work, "desk", null), work);
        Assert.Equal(WorkspaceMode.Assistant, (await SelectionAsync()).Mode);
        Assert.Equal(TelegramBotTexts.AssistantMode, LastReply);
    }

    [Fact]
    public async Task In_work_mode_text_is_typed_into_the_selected_tab_and_never_queued_for_the_assistant()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        await Send("run the tests\r\nplease");

        var (user, machine, command) = Assert.Single(_relay.Commands);
        Assert.Equal((Ana, "desk"), (user, machine));
        Assert.Equal(BridgeCommand.SendText("12-2", "run the tests\nplease"), command);
        Assert.Empty(_telegram.Sent);
        Assert.Empty(_relay.Queued);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
    }

    [Theory]
    [InlineData("!rm -rf ~")]
    [InlineData("hello\n  !whoami")]
    [InlineData("\u200B!whoami")]
    public async Task In_work_mode_shell_mode_lines_are_refused_and_never_typed(string text)
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        await Send(text);

        Assert.Empty(_relay.Commands);
        Assert.Equal(TelegramBotTexts.ShellModeNotAllowed, LastReply);
    }

    [Fact]
    public async Task In_assistant_mode_text_still_goes_to_the_assistant_queue()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Assistant, "desk", "12-2");

        await Send("what did I spend?");

        Assert.Empty(_relay.Commands);
        Assert.Equal([Ana], _relay.Queued);
        Assert.Single(await _db.AllAsync<ConversationMessage>());
    }

    [Fact]
    public async Task In_work_mode_without_a_tab_the_user_is_asked_to_pick_one()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", null);

        await Send("hello");

        Assert.Equal(TelegramBotTexts.PickTab, LastReply);
        Assert.Empty(_relay.Commands);
    }

    [Fact]
    public async Task In_work_mode_text_for_a_tab_of_an_offline_pc_is_kept_and_the_user_told_why()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "laptop", "40-1");

        await Send("hello");

        Assert.Empty(_relay.Commands);
        Assert.Empty(_relay.Queued);
        var notice = Assert.Single(_telegram.WithKeyboard);
        Assert.StartsWith("📥 laptop is offline (no connection). Queued", notice.Text);
        Assert.Equal(TerminalDeliveryStatus.Pending, Assert.Single(await _db.AllAsync<TerminalDelivery>()).Status);
    }

    [Fact]
    public async Task Unknown_slash_commands_in_work_mode_belong_to_the_tabs_claude()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-1");

        await Send("/compact");

        Assert.Equal(BridgeCommand.SendText("12-1", "/compact"), Assert.Single(_relay.Commands).Command);
    }

    [Theory]
    [InlineData("/tab 2", "12-2")]
    [InlineData("/tab INFRA", "12-3")]
    [InlineData("/tab we", "12-2")]
    public async Task Tab_selects_by_position_or_title(string text, string expected)
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", null);

        await Send(text);

        Assert.Equal(expected, (await SelectionAsync()).TabId);
    }

    [Fact]
    public async Task Pc_selects_one_of_the_users_machines_and_drops_the_tab()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-1");

        await Send("/pc LAPTOP");

        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Work, "laptop", null), await SelectionAsync());
    }

    [Fact]
    public async Task Pc_with_another_users_machine_name_selects_nothing()
    {
        await LinkAsync();

        await Send("/pc bobsbox");

        Assert.Equal(TelegramBotTexts.UnknownPc, LastReply);
        Assert.Equal(GetSelectionResponse.Default, await SelectionAsync());
    }

    [Fact]
    public async Task Clear_clears_the_tab_in_work_mode_and_resets_the_conversation_in_assistant_mode()
    {
        await LinkAsync();
        await Send("hello assistant");
        await SelectAsync(WorkspaceMode.Work, "desk", "12-1");

        await Send("/clear");
        var cleared = LastReply;
        await SelectAsync(WorkspaceMode.Assistant, "desk", "12-1");
        await Send("/clear");

        Assert.Equal(BridgeCommand.Clear("12-1"), Assert.Single(_relay.Commands).Command);
        Assert.Equal("🧹 Sent /clear to api on desk.", cleared);
        Assert.Single(_relay.Resets);
        Assert.Equal(TelegramBotTexts.NewConversation, LastReply);
    }

    [Fact]
    public async Task Panel_sends_a_pinned_dashboard_with_buttons()
    {
        await LinkAsync();

        await Send("/panel");

        var sent = Assert.Single(_telegram.WithKeyboard);
        Assert.Equal(AnaChat, sent.ChatId);
        Assert.Contains(sent.Keyboard.Rows.SelectMany(r => r), b => b.Text == TelegramDashboard.WorkButton);
        Assert.Single(_telegram.Pins);
    }

    [Fact]
    public async Task Buttons_select_machines_and_tabs_and_are_always_answered()
    {
        await LinkAsync();

        await Press(TelegramCallbacks.SelectMachine("desk"));
        await Press(TelegramCallbacks.SelectTab("12-3"));
        await Press(TelegramCallbacks.Work);

        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Work, "desk", "12-3"), await SelectionAsync());
        Assert.Equal(3, _telegram.Answers.Count);
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public async Task A_button_can_never_select_or_command_another_users_machine()
    {
        await LinkAsync();

        await Press(TelegramCallbacks.SelectMachine("bobsbox"));
        await Press(TelegramCallbacks.GoTo("bobsbox", "99-1"));
        await Press(TelegramCallbacks.Answer("bobsbox", "99-1", "1"));

        Assert.Equal(GetSelectionResponse.Default, await SelectionAsync());
        Assert.Equal(GetSelectionResponse.Default, await SelectionAsync(Bob));
        Assert.Empty(_relay.Commands);
        Assert.Equal([TelegramBotTexts.UnknownPc, TelegramBotTexts.UnknownTab, TelegramBotTexts.UnknownTab], _telegram.Answers.Select(a => a.Text));
    }

    [Fact]
    public async Task Answer_buttons_answer_the_waiting_prompt_of_that_tab()
    {
        await LinkAsync();

        await Press(TelegramCallbacks.Answer("desk", "12-3", "2"));

        var (user, machine, command) = Assert.Single(_relay.Commands);
        Assert.Equal((Ana, "desk", BridgeCommand.Answer("12-3", "2")), (user, machine, command));
    }

    [Fact]
    public async Task Go_to_selects_the_tab_in_work_mode()
    {
        await LinkAsync();

        await Press(TelegramCallbacks.GoTo("desk", "12-2"));

        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Work, "desk", "12-2"), await SelectionAsync());
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("m:deadbeef")]
    public async Task Unknown_or_stale_buttons_are_answered_and_change_nothing(string data)
    {
        await LinkAsync();

        await Press(data);

        Assert.Single(_telegram.Answers);
        Assert.Equal(GetSelectionResponse.Default, await SelectionAsync());
    }

    [Fact]
    public async Task Buttons_pressed_outside_a_private_chat_or_by_an_unknown_chat_do_nothing()
    {
        await LinkAsync();

        await Press(TelegramCallbacks.Work, isPrivate: false);
        await Press(TelegramCallbacks.Work, chat: 999);

        Assert.Equal([TelegramBotTexts.PrivateChatOnly, TelegramBotTexts.NotLinked(null)], _telegram.Answers.Select(a => a.Text));
        Assert.Equal(GetSelectionResponse.Default, await SelectionAsync());
    }

    [Fact]
    public async Task Status_lists_each_named_machine()
    {
        await LinkAsync();
        _relay.Presence = new Application.Common.Abstractions.AgentPresence(true, TestClock.DefaultStart, "0.2.0");

        await Send("/status");

        Assert.Equal(
            "Your agent is online (version 0.2.0). Last seen 2026-01-15 09:00 UTC.\n" +
            "🟢 desk online, agent 0.2.0, terminal with 4 tab(s)\n" +
            "⚪ laptop offline since 2026-01-15 09:00 UTC, agent 0.2.0",
            LastReply);
    }
}
