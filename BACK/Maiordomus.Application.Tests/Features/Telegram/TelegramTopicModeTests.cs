using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.CreateLinkCode;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// Topic mode: one topic for the assistant and one per project (git remote, the same on every PC); the topic a
/// message is written in decides where it goes, and text for a project goes to the PC chosen for it.
/// </summary>
public class TelegramTopicModeTests
{
    private const long AnaChat = 100;
    private const string Repo = "github.com/owner/repo";
    private static readonly Guid Ana = Guid.NewGuid();

    private static readonly MachinePresence Desk = new("desk", true, TestClock.DefaultStart, "0.3.0", true,
    [
        new BridgeTab("12-1", "api", BridgeTabState.Idle, true, true, null, "/srv/repo", Repo),
        new BridgeTab("12-2", "notes", BridgeTabState.Idle, false, true, null, "/srv/notes"),
    ]);

    private static readonly MachinePresence Laptop = new("laptop", true, TestClock.DefaultStart, "0.3.0", true,
        [new BridgeTab("40-1", "repo", BridgeTabState.Idle, true, true, null, "C:/dev/repo", Repo)]);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new() { TopicsEnabled = true };
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly TelegramTopics _topics;
    private readonly TelegramWorkspace _workspace;

    public TelegramTopicModeTests()
    {
        var scopes = Scopes(_db, _clock);
        _topics = new TelegramTopics(_telegram, new FakeBotInfo(), scopes, _clock, NullLogger<TelegramTopics>.Instance);
        _workspace = new TelegramWorkspace(_telegram, _relay, scopes, _clock, NullLogger<TelegramWorkspace>.Instance, _background, _topics);
        _relay.Machines[Ana] = [Desk];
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
            NullLogger<TelegramUpdateHandler>.Instance,
            _topics);

    private Task LinkAsync() => _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart });

    /// <summary>Handles the message, then waits for the delivery outbox to type whatever it accepted.</summary>
    private async Task Send(string text, int? thread = null, int messageId = 5)
    {
        await Handler().HandleAsync(new TelegramIncomingMessage(AnaChat, messageId, text, IsPrivateChat: true, thread), Ct);
        await _workspace.Outbox.WhenIdleAsync();
    }

    private Task Press(string data, int? thread = null) =>
        Handler().HandleCallbackAsync(new TelegramIncomingCallback("cb-1", AnaChat, data, IsPrivateChat: true, thread), Ct);

    /// <summary>Opens the repository's topic from the dashboard on a machine and returns its thread.</summary>
    private async Task<int> OpenRepoAsync(string machine = "desk")
    {
        await Press(TelegramCallbacks.OpenProject(machine, Repo));
        await _background.WhenIdleAsync();
        return Assert.Single(await _db.AllAsync<TelegramTopic>(), t => t.Key == Repo).ThreadId;
    }

    private List<BridgeCommand> TypedInto(string machine) =>
        [.. _relay.Commands.Where(c => c.Machine == machine && c.Command.Kind == BridgeCommandKind.SendText).Select(c => c.Command)];

    [Fact]
    public async Task Text_outside_any_project_topic_goes_to_the_assistant()
    {
        await LinkAsync();

        await Send("remind me to pay rent");

        Assert.Equal([Ana], _relay.Queued);
        Assert.Empty(_relay.Commands);
    }

    [Fact]
    public async Task The_assistants_replies_go_to_its_own_topic_created_once()
    {
        await LinkAsync();
        var channel = new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance, _topics);

        await channel.SendAsync("100", "first", Ct);
        await channel.SendAsync("100", "second", Ct);

        var created = Assert.Single(_telegram.CreatedTopics);
        Assert.Equal(TelegramTopics.AssistantTitle, created.Name);
        Assert.Equal([(created.ThreadId, "first"), (created.ThreadId, "second")], _telegram.InTopics.Select(m => (m.ThreadId!.Value, m.Text)));
    }

    [Fact]
    public async Task Opening_a_project_creates_its_topic_and_shows_where_it_stands_there()
    {
        await LinkAsync();
        _relay.Results[BridgeCommandKind.LastReply] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Text: "Tests pass.");

        var thread = await OpenRepoAsync();

        Assert.Contains(_telegram.CreatedTopics, t => t.Name == "📁 repo" && t.ThreadId == thread);
        var inTopic = _telegram.InTopics.Where(m => m.ThreadId == thread).Select(m => m.Text).ToList();
        Assert.Equal(["📌 repo · desk · api", "💬 Last reply in api:\nTests pass."], inTopic);
        Assert.Equal("📁 repo on desk.", Assert.Single(_telegram.Answers).Text);
    }

    [Fact]
    public async Task Text_in_a_project_topic_is_typed_into_its_tab_on_the_chosen_pc()
    {
        await LinkAsync();
        var thread = await OpenRepoAsync();

        await Send("run the tests", thread);

        Assert.Equal([BridgeCommand.SendText("12-1", "run the tests")], TypedInto("desk"));
        Assert.Empty(_relay.Queued);
    }

    [Fact]
    public async Task Other_slash_commands_in_a_project_topic_go_to_the_tabs_claude()
    {
        await LinkAsync();
        var thread = await OpenRepoAsync();

        await Send("/compact", thread);

        Assert.Equal([BridgeCommand.SendText("12-1", "/compact")], TypedInto("desk"));
    }

    [Fact]
    public async Task The_same_remote_on_another_pc_is_the_same_topic()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Laptop];
        var thread = await OpenRepoAsync("desk");

        await Press(TelegramCallbacks.OpenProject("laptop", Repo));

        Assert.Single(_telegram.CreatedTopics, t => t.Name == "📁 repo");
        await Send("hello", thread);
        Assert.Equal([BridgeCommand.SendText("40-1", "hello")], TypedInto("laptop"));
    }

    [Fact]
    public async Task A_project_open_on_several_pcs_with_none_chosen_asks_which_one()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Laptop];
        await _db.AddAsync(new TelegramTopic { UserId = Ana, Key = Repo, ChatId = AnaChat, ThreadId = 77, Title = "repo" });

        await Send("hello", 77);

        Assert.Empty(TypedInto("desk"));
        Assert.Empty(TypedInto("laptop"));
        var ask = _telegram.InTopics[^1];
        Assert.Equal((77, TelegramBotTexts.PickProjectMachine("repo")), (ask.ThreadId, ask.Text));
        Assert.Equal(
            [TelegramCallbacks.SwitchMachine(Repo, "desk"), TelegramCallbacks.SwitchMachine(Repo, "laptop")],
            ask.Keyboard!.Rows.SelectMany(r => r).Select(b => b.Data));
    }

    [Fact]
    public async Task The_switch_button_sends_the_projects_text_to_that_pc_from_then_on()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Laptop];
        var thread = await OpenRepoAsync("desk");

        await Press(TelegramCallbacks.SwitchMachine(Repo, "laptop"), thread);
        await Send("hello", thread);

        Assert.Equal("💻 repo → laptop.", _telegram.Answers[^1].Text);
        Assert.Equal([BridgeCommand.SendText("40-1", "hello")], TypedInto("laptop"));
        Assert.Empty(TypedInto("desk"));
    }

    [Fact]
    public async Task Pc_with_a_name_in_a_project_topic_switches_the_pc()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Laptop];
        var thread = await OpenRepoAsync("desk");

        await Send("/pc laptop", thread);
        await Send("hello", thread);

        Assert.Equal([BridgeCommand.SendText("40-1", "hello")], TypedInto("laptop"));
    }

    [Fact]
    public async Task Clear_in_a_project_topic_clears_its_tab_and_in_the_assistant_topic_starts_a_new_conversation()
    {
        await LinkAsync();
        var thread = await OpenRepoAsync();

        await Send("/clear", thread);

        Assert.Contains(_relay.Commands, c => c.Machine == "desk" && c.Command == BridgeCommand.Clear("12-1"));
        Assert.Empty(_relay.Resets);
        await Send("hello");
        await Send("/clear");
        Assert.Equal(TelegramBotTexts.NewConversation, _telegram.Sent[^1].Text);
    }

    [Fact]
    public async Task A_closed_tab_keeps_its_topic_and_its_text_waits_for_the_tab_in_that_topic()
    {
        await LinkAsync();
        var thread = await OpenRepoAsync();
        _relay.Machines[Ana] = [Desk with { Tabs = [] }];

        await Send("hello", thread);

        Assert.Empty(TypedInto("desk"));
        Assert.Equal(thread, _telegram.InTopics[^1].ThreadId);
        Assert.StartsWith("📥 12-1 on desk is not open any more. Queued", _telegram.InTopics[^1].Text);
        Assert.Single(await _db.AllAsync<TelegramTopic>(), t => t.Key == Repo);
        var delivery = Assert.Single(await _db.AllAsync<TerminalDelivery>());
        Assert.Equal((TerminalDeliveryStatus.Pending, Repo), (delivery.Status, delivery.ProjectKey));

        _relay.Machines[Ana] = [Desk];
        await _workspace.MachinesChangedAsync(Ana, Ct);
        await _workspace.Outbox.WhenIdleAsync();

        Assert.Equal([BridgeCommand.SendText("12-1", "hello")], TypedInto("desk"));
    }

    [Fact]
    public async Task A_finished_turn_goes_to_its_projects_topic_without_a_go_to_button()
    {
        await LinkAsync();

        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-1", "api", 3000, "Done."), Ct);

        var topic = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal(Repo, topic.Key);
        var message = Assert.Single(_telegram.InTopics);
        Assert.Equal((topic.ThreadId, "✅ desk · api (3s)\n\nDone."), (message.ThreadId!.Value, message.Text));
        Assert.Null(message.Keyboard);
    }

    private static BridgeTurnFinished TurnWith(BridgeTurnPrompt? prompt, string text = "Done.") => new("desk", "12-1", "api", 3000, text, prompt);

    [Fact]
    public async Task A_prompt_typed_at_the_computer_is_quoted_in_the_projects_topic_before_the_reply()
    {
        await LinkAsync();

        // A delivery id the outbox does not know is no reason to hide what the terminal says was typed there.
        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("add a login page\nwith tests", false, BridgeTurnPrompt.Terminal, "unknown-1")), Ct);

        var thread = Assert.Single(await _db.AllAsync<TelegramTopic>()).ThreadId;
        Assert.Equal(
            [(thread, "🗣 You · from desk · api\nadd a login page\nwith tests"), (thread, "✅ desk · api (3s)\n\nDone.")],
            _telegram.InTopics.Select(m => (m.ThreadId!.Value, m.Text)));
        var echo = Assert.Single(_telegram.Quoted).Message;
        Assert.Equal("add a login page\nwith tests", echo.Text.Substring(echo.QuoteOffset, echo.QuoteLength));
    }

    [Fact]
    public async Task An_echo_into_a_deleted_topic_lands_in_the_recreated_one_and_the_reply_follows_it()
    {
        await LinkAsync();
        var gone = (await _topics.EnsureAsync(Ana, AnaChat, Repo, "repo", Ct))!.ThreadId;
        _telegram.GoneTopics.Add(gone);

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("hello", false, BridgeTurnPrompt.Terminal)), Ct);

        var recreated = Assert.Single(await _db.AllAsync<TelegramTopic>()).ThreadId;
        Assert.NotEqual(gone, recreated);
        Assert.Equal(
            [(recreated, "🗣 You · from desk · api\nhello"), (recreated, "✅ desk · api (3s)\n\nDone.")],
            _telegram.InTopics.Select(m => (m.ThreadId!.Value, m.Text)));
    }

    [Fact]
    public void A_quote_has_no_footer_unless_cut_and_never_ends_in_whitespace_telegram_would_trim()
    {
        var echo = TelegramDashboard.PromptEcho(TurnWith(null), new BridgeTurnPrompt("hello\n", false, BridgeTurnPrompt.Terminal));

        Assert.Equal("🗣 You · from desk · api\nhello", echo.Text);
        Assert.Equal(echo.Text.Length, echo.QuoteOffset + echo.QuoteLength);
    }

    [Fact]
    public void The_echo_label_names_the_tab_cleaned_and_capped()
    {
        var turn = new BridgeTurnFinished("desk", "12-1", "a‮b" + new string('t', 100), 1, "x");

        var echo = TelegramDashboard.PromptEcho(turn, new BridgeTurnPrompt("hi", false, BridgeTurnPrompt.Terminal));

        Assert.Equal("🗣 You · from desk · ab" + new string('t', TelegramDashboard.MaxEchoTabTitle - 2) + "\nhi", echo.Text);
        Assert.Equal("🗣 You · from desk · 12-1\nhi", TelegramDashboard.PromptEcho(new BridgeTurnFinished("desk", "12-1", " ", 1, "x"), new BridgeTurnPrompt("hi", false, BridgeTurnPrompt.Terminal)).Text);
    }

    [Fact]
    public async Task Secret_shaped_values_in_the_prompt_are_hidden_and_the_footer_says_so()
    {
        await LinkAsync();
        var key = "sk-" + new string('k', 40);

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt($"deploy with password=hunter2 and {key}", false, BridgeTurnPrompt.Terminal)), Ct);

        var echo = Assert.Single(_telegram.Quoted).Message;
        Assert.Equal("🗣 You · from desk · api\ndeploy with password=••• and •••\n" + TelegramBotTexts.SomeValuesHidden, echo.Text);
        Assert.DoesNotContain("hunter2", echo.Text);
        Assert.DoesNotContain(key, echo.Text);
        Assert.Equal("deploy with password=••• and •••", echo.Text.Substring(echo.QuoteOffset, echo.QuoteLength));
    }

    [Fact]
    public void A_prompt_the_agent_already_masked_still_says_values_were_hidden_also_when_cut()
    {
        var echo = TelegramDashboard.PromptEcho(TurnWith(null), new BridgeTurnPrompt("token: •••", true, BridgeTurnPrompt.Terminal));

        Assert.Equal("🗣 You · from desk · api\ntoken: •••\n" + TelegramBotTexts.Truncated + " " + TelegramBotTexts.SomeValuesHidden, echo.Text);
    }

    [Fact]
    public async Task Echo_off_posts_only_the_reply_until_echo_on_and_is_kept_per_user()
    {
        await LinkAsync();

        await Send("/echo off");
        Assert.Equal(TelegramBotTexts.EchoOff, _telegram.Sent[^1].Text);
        Assert.False(Assert.Single(await _db.AllAsync<WorkspaceSelection>()).EchoPrompts);
        await Send("/echo");
        Assert.Equal(TelegramBotTexts.EchoOff, _telegram.Sent[^1].Text);
        await Send("/echo maybe");
        Assert.Equal(TelegramBotTexts.EchoUsage, _telegram.Sent[^1].Text);

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("quiet", false, BridgeTurnPrompt.Terminal)), Ct);
        Assert.Empty(_telegram.Quoted);
        Assert.Equal("✅ desk · api (3s)\n\nDone.", _telegram.InTopics[^1].Text);

        await Send("/echo on");
        Assert.Equal(TelegramBotTexts.EchoOn, _telegram.Sent[^1].Text);
        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("loud", false, BridgeTurnPrompt.Terminal)), Ct);
        Assert.Equal("🗣 You · from desk · api\nloud", Assert.Single(_telegram.Quoted).Message.Text);
    }

    [Fact]
    public async Task Echo_in_a_project_topic_is_a_bot_command_never_typed_into_the_tab()
    {
        await LinkAsync();
        var thread = await OpenRepoAsync();

        await Send("/echo off", thread);

        Assert.Empty(TypedInto("desk"));
        Assert.Equal(TelegramBotTexts.EchoOff, _telegram.Sent[^1].Text);
        Assert.False(Assert.Single(await _db.AllAsync<WorkspaceSelection>()).EchoPrompts);
    }

    [Fact]
    public void A_token_cut_at_the_end_of_a_truncated_prompt_is_hidden_on_the_server_too()
    {
        var echo = TelegramDashboard.PromptEcho(TurnWith(null), new BridgeTurnPrompt("here it is: ghp_" + "ab", true, BridgeTurnPrompt.Terminal));

        Assert.Equal("🗣 You · from desk · api\nhere it is: •••\n" + TelegramBotTexts.Truncated + " " + TelegramBotTexts.SomeValuesHidden, echo.Text);
    }

    [Fact]
    public async Task Echo_counts_of_quiet_tabs_are_forgotten()
    {
        await LinkAsync();
        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("one", false, BridgeTurnPrompt.Terminal)), Ct);
        Assert.Equal(1, _workspace.TrackedEchoTabs);

        _clock.Advance(TelegramWorkspace.EchoWindow);
        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-2", "notes", 1000, "ok", new BridgeTurnPrompt("two", false, BridgeTurnPrompt.Terminal)), Ct);

        Assert.Equal(1, _workspace.TrackedEchoTabs);
        Assert.Equal(2, _telegram.Quoted.Count);
    }

    [Fact]
    public async Task At_most_six_echoes_per_tab_a_minute_the_replies_all_go_out()
    {
        await LinkAsync();

        for (var i = 0; i < TelegramWorkspace.MaxEchoesPerTab + 1; i++)
        {
            await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt($"step {i}", false, BridgeTurnPrompt.Terminal), $"r{i}"), Ct);
        }

        Assert.Equal(TelegramWorkspace.MaxEchoesPerTab, _telegram.Quoted.Count);
        Assert.Equal(TelegramWorkspace.MaxEchoesPerTab + 1, _telegram.InTopics.Count(m => m.Text.StartsWith("✅", StringComparison.Ordinal)));

        _clock.Advance(TelegramWorkspace.EchoWindow);
        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("later", false, BridgeTurnPrompt.Terminal)), Ct);
        Assert.EndsWith("\nlater", _telegram.Quoted[^1].Message.Text);
    }

    [Fact]
    public async Task A_failing_delivery_lookup_costs_the_echo_never_the_reply()
    {
        await LinkAsync();
        var outbox = new Maiordomus.Application.Features.Terminal.TerminalOutbox(_relay, new FailingScopes(), _clock, NullLogger<Maiordomus.Application.Features.Terminal.TerminalOutbox>.Instance);
        var workspace = new TelegramWorkspace(_telegram, _relay, Scopes(_db, _clock), _clock, NullLogger<TelegramWorkspace>.Instance, _background, _topics, outbox);

        await workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("hi", false, BridgeTurnPrompt.Terminal, Guid.NewGuid().ToString())), Ct);

        Assert.Empty(_telegram.Quoted);
        Assert.Equal("✅ desk · api (3s)\n\nDone.", Assert.Single(_telegram.InTopics).Text);
    }

    /// <summary>A database that cannot be reached: every scope fails to open.</summary>
    private sealed class FailingScopes : Microsoft.Extensions.DependencyInjection.IServiceScopeFactory
    {
        public Microsoft.Extensions.DependencyInjection.IServiceScope CreateScope() => throw new InvalidOperationException("database down");
    }

    [Fact]
    public async Task Markup_and_links_in_the_prompt_are_quoted_as_typed_never_parsed()
    {
        await LinkAsync();
        const string typed = "<b>bold</b> *star* _u_ [site](https://example.com) &amp; `code`";

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt(typed, false, BridgeTurnPrompt.Terminal)), Ct);

        var echo = Assert.Single(_telegram.Quoted).Message;
        Assert.Equal("🗣 You · from desk · api\n" + typed, echo.Text);
        Assert.Equal((echo.Text.Length - typed.Length, typed.Length), (echo.QuoteOffset, echo.QuoteLength));
    }

    [Fact]
    public async Task A_prompt_the_terminal_cut_says_so_after_the_quote_and_always_fits_one_message()
    {
        await LinkAsync();
        var prompt = new string('a', BridgeRules.MaxPromptLength);

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt(prompt, true, BridgeTurnPrompt.Terminal)), Ct);

        var echo = Assert.Single(_telegram.Quoted).Message;
        Assert.EndsWith(prompt + "\n" + TelegramBotTexts.Truncated, echo.Text);
        Assert.True(echo.Text.Length <= TelegramText.MaxLength);
        Assert.Equal(prompt, echo.Text.Substring(echo.QuoteOffset, echo.QuoteLength));

        var huge = TelegramDashboard.PromptEcho(TurnWith(null), new BridgeTurnPrompt(new string('b', 5000), true, BridgeTurnPrompt.Terminal));
        Assert.Equal(TelegramText.MaxLength, huge.Text.Length);
        Assert.EndsWith("b\n" + TelegramBotTexts.Truncated, huge.Text);

        // 4 000 code points the terminal did not cut can still be 8 000 UTF-16 units: cut to fit, and said so.
        var emoji = TelegramDashboard.PromptEcho(TurnWith(null), new BridgeTurnPrompt(string.Concat(Enumerable.Repeat("😀", BridgeRules.MaxPromptLength)), false, BridgeTurnPrompt.Terminal));
        Assert.True(emoji.Text.Length <= TelegramText.MaxLength);
        Assert.EndsWith("😀\n" + TelegramBotTexts.Truncated, emoji.Text);
        Assert.False(char.IsHighSurrogate(emoji.Text[emoji.QuoteOffset + emoji.QuoteLength - 1]));
    }

    [Fact]
    public async Task Prompts_from_chat_or_without_a_prompt_get_no_echo()
    {
        await LinkAsync();
        var delivery = Guid.NewGuid();
        await _db.AddAsync(new TerminalDelivery
        {
            Id = delivery, UserId = Ana, Machine = "desk", TabId = "12-1", Text = "from chat", Status = TerminalDeliveryStatus.Delivered,
            CreatedAt = TestClock.DefaultStart, UpdatedAt = TestClock.DefaultStart, DeliveredAt = TestClock.DefaultStart, NextAttemptAt = TestClock.DefaultStart,
        });

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("from chat", false, BridgeTurnPrompt.Bridge), "1"), Ct);
        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("from chat", false, BridgeTurnPrompt.Terminal, delivery.ToString()), "2"), Ct);
        await _workspace.TurnFinishedAsync(Ana, TurnWith(null, "3"), Ct);
        await _workspace.Outbox.WhenIdleAsync();

        Assert.Empty(_telegram.Quoted);
        Assert.Equal(["✅ desk · api (3s)\n\n1", "✅ desk · api (3s)\n\n2", "✅ desk · api (3s)\n\n3"], _telegram.InTopics.Select(m => m.Text));
    }

    [Fact]
    public async Task A_tab_with_remote_control_off_gets_its_reply_but_no_echo()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk with { Tabs = [Desk.Tabs[0] with { Remote = false }] }];

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("secret", false, BridgeTurnPrompt.Terminal)), Ct);

        Assert.Empty(_telegram.Quoted);
        Assert.Equal("✅ desk · api (3s)\n\nDone.", Assert.Single(_telegram.InTopics).Text);
    }

    [Fact]
    public async Task A_failed_echo_never_holds_back_the_reply()
    {
        await LinkAsync();
        await _topics.EnsureAsync(Ana, AnaChat, Repo, "repo", Ct);
        _telegram.SendFailures.Enqueue(new HttpRequestException("down"));

        await _workspace.TurnFinishedAsync(Ana, TurnWith(new BridgeTurnPrompt("hi", false, BridgeTurnPrompt.Terminal)), Ct);

        Assert.Empty(_telegram.Quoted);
        Assert.Equal("✅ desk · api (3s)\n\nDone.", Assert.Single(_telegram.InTopics).Text);
    }

    [Fact]
    public async Task A_waiting_tab_asks_in_its_projects_topic_with_answer_buttons_only()
    {
        await LinkAsync();

        await _workspace.NeedsYouAsync(Ana, new BridgeNeedsYou("desk", "12-1", "api", "Permission: Bash", [new BridgeOption("1", "Yes")]), Ct);

        var message = Assert.Single(_telegram.InTopics);
        Assert.DoesNotContain(message.Keyboard!.Rows.SelectMany(r => r), b => b.Text == TelegramDashboard.GoToButton);
        Assert.Contains(message.Keyboard.Rows.SelectMany(r => r), b => b.Data == TelegramCallbacks.Answer("desk", "12-1", "1"));
    }

    [Fact]
    public async Task A_deleted_topic_is_created_again_and_the_message_still_arrives()
    {
        await LinkAsync();
        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-1", "api", 1000, "One."), Ct);
        var first = Assert.Single(_telegram.CreatedTopics).ThreadId;
        _telegram.GoneTopics.Add(first);

        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-1", "api", 1000, "Two."), Ct);

        var second = _telegram.CreatedTopics[^1].ThreadId;
        Assert.NotEqual(first, second);
        Assert.Equal(second, Assert.Single(await _db.AllAsync<TelegramTopic>()).ThreadId);
        Assert.Equal((second, "✅ desk · api (1s)\n\nTwo."), (_telegram.InTopics[^1].ThreadId!.Value, _telegram.InTopics[^1].Text));
    }

    [Fact]
    public async Task Text_in_a_topic_the_user_made_reaches_nothing()
    {
        await LinkAsync();

        await Send("hello", thread: 999);

        Assert.Equal(TelegramTopics.AssistantTitle, Assert.Single(_telegram.CreatedTopics).Name);
        Assert.Empty(_relay.Queued);
        Assert.Empty(_relay.Commands);
        Assert.Equal((999, TelegramBotTexts.UnknownTopic), (_telegram.InTopics[^1].ThreadId, _telegram.InTopics[^1].Text));
    }

    [Fact]
    public async Task The_dashboard_lists_the_projects_of_the_pc_and_links_the_opened_one()
    {
        await LinkAsync();

        await Send("/panel");
        var dashboard = Assert.Single(_telegram.WithKeyboard);
        Assert.Contains("Projects on desk:", dashboard.Text);
        Assert.Contains(dashboard.Keyboard.Rows.SelectMany(r => r), b => b.Data == TelegramCallbacks.OpenProject("desk", Repo));

        var thread = await OpenRepoAsync();
        await _workspace.RefreshAsync(Ana);

        var link = _telegram.Edits[^1].Keyboard.Rows.SelectMany(r => r).Single(b => b.Url is not null);
        Assert.Equal(($"{TelegramDashboard.OpenTopicPrefix}repo", $"https://t.me/maiordomus_test_bot/{thread}"), (link.Text, link.Url));
    }

    [Fact]
    public async Task A_confirmation_the_assistant_asks_for_goes_to_its_topic()
    {
        await LinkAsync();
        var confirmations = new TelegramTerminalConfirmations(_telegram, Scopes(_db, _clock), _topics);

        await confirmations.AskAsync(Ana, "abcdef012345", "Clone a repo?", Ct);

        var assistant = Assert.Single(_telegram.CreatedTopics);
        Assert.Equal(TelegramTopics.AssistantTitle, assistant.Name);
        var message = Assert.Single(_telegram.InTopics);
        Assert.Equal((assistant.ThreadId, "Clone a repo?"), (message.ThreadId!.Value, message.Text));
        Assert.Equal(TelegramTerminalConfirmations.Keyboard("abcdef012345"), message.Keyboard);
    }

    [Fact]
    public async Task Mode_commands_point_to_the_topics_instead()
    {
        await LinkAsync();

        await Send("/work");

        Assert.Equal(TelegramBotTexts.TopicsHint, _telegram.Sent[^1].Text);
    }

    [Fact]
    public async Task The_first_message_creates_the_assistants_topic_once()
    {
        await LinkAsync();

        await Send("hello");
        await Send("again", messageId: 6);

        var created = Assert.Single(_telegram.CreatedTopics);
        Assert.Equal(TelegramTopics.AssistantTitle, created.Name);
        var stored = Assert.Single(await _db.AllAsync<TelegramTopic>());
        Assert.Equal((WorkspaceProjects.AssistantKey, created.ThreadId), (stored.Key, stored.ThreadId));
        Assert.Equal([Ana, Ana], _relay.Queued);
    }

    [Fact]
    public async Task A_button_press_creates_the_assistants_topic_too()
    {
        await LinkAsync();

        await Press(TelegramCallbacks.Refresh);

        Assert.Equal(TelegramTopics.AssistantTitle, Assert.Single(_telegram.CreatedTopics).Name);
    }

    [Fact]
    public async Task Linking_the_chat_creates_the_assistants_topic()
    {
        var code = await new CreateLinkCodeHandler(_db.New(), new FixedSecrets(), _clock).ExecuteAsync(Ct, new CreateLinkCodeRequest(Ana));

        await Send($"/start {code.Code}");

        Assert.Equal(TelegramBotTexts.Linked, _telegram.Sent[0].Text);
        Assert.Equal(TelegramTopics.AssistantTitle, Assert.Single(_telegram.CreatedTopics).Name);
    }

    [Fact]
    public async Task A_failing_topic_creation_does_not_stop_the_message()
    {
        await LinkAsync();
        _telegram.CreateTopicFailure = new HttpRequestException("down");

        await Send("remind me to pay rent");

        Assert.Equal([Ana], _relay.Queued);
        Assert.Empty(await _db.AllAsync<TelegramTopic>());
    }

    [Theory]
    [InlineData("/asistente")]
    [InlineData("/assistant")]
    public async Task Asistente_in_a_project_topic_is_a_bot_command_that_only_links_an_existing_assistant_topic(string command)
    {
        await LinkAsync();
        var thread = await OpenRepoAsync();
        var sentBefore = _telegram.InTopics.Count;

        await Send(command, thread);

        var assistant = Assert.Single(_telegram.CreatedTopics, t => t.Name == TelegramTopics.AssistantTitle).ThreadId;
        var reply = Assert.Single(_telegram.InTopics.Skip(sentBefore));
        Assert.Equal((thread, TelegramBotTexts.AssistantTopicLink($"https://t.me/maiordomus_test_bot/{assistant}")), (reply.ThreadId!.Value, reply.Text));
        Assert.DoesNotContain(_telegram.Sent, m => m.Text == TelegramBotTexts.AssistantTopicGreeting);
        Assert.DoesNotContain(_relay.Commands, c => c.Command.Kind == BridgeCommandKind.SendText);
    }

    [Fact]
    public async Task Asistente_creating_the_topic_greets_in_it_and_answers_once_with_the_link()
    {
        await LinkAsync();

        await Send("/asistente");

        var assistant = Assert.Single(_telegram.CreatedTopics).ThreadId;
        var greeting = Assert.Single(_telegram.InTopics);
        Assert.Equal((assistant, TelegramBotTexts.AssistantTopicGreeting), (greeting.ThreadId!.Value, greeting.Text));
        Assert.Equal(
            [TelegramBotTexts.AssistantTopicGreeting, TelegramBotTexts.AssistantTopicLink($"https://t.me/maiordomus_test_bot/{assistant}")],
            _telegram.Sent.Select(m => m.Text));
    }

    [Fact]
    public async Task Asistente_with_an_existing_topic_only_links_it()
    {
        await LinkAsync();
        await Send("hello");
        var assistant = Assert.Single(_telegram.CreatedTopics).ThreadId;

        await Send("/asistente", messageId: 6);

        Assert.Single(_telegram.CreatedTopics);
        Assert.Equal([TelegramBotTexts.AssistantTopicLink($"https://t.me/maiordomus_test_bot/{assistant}")], _telegram.Sent.Select(m => m.Text));
    }

    [Fact]
    public async Task Asistente_when_the_topic_cannot_be_created_answers_unavailable_once_and_skips_the_cooldown()
    {
        await LinkAsync();
        _telegram.CreateTopicFailure = new HttpRequestException("down");
        await Send("hello");

        await Send("/asistente", messageId: 6);

        Assert.Equal(2, _telegram.CreateTopicAttempts);
        Assert.Equal([TelegramBotTexts.AssistantTopicUnavailable], _telegram.Sent.Select(m => m.Text));
    }

    [Fact]
    public async Task Asistente_when_the_greeting_fails_answers_unavailable_once()
    {
        await LinkAsync();
        _telegram.TopicSendFailure = new HttpRequestException("down");

        await Send("/asistente");

        Assert.Equal([TelegramBotTexts.AssistantTopicUnavailable], _telegram.Sent.Select(m => m.Text));
    }

    [Fact]
    public async Task An_asleep_user_creates_no_topic_until_wake()
    {
        await LinkAsync();
        await _workspace.SleepAsync(Ana, Ct);

        await Send("hello");
        await Send("/status", messageId: 6);
        await Press(TelegramCallbacks.Refresh);

        Assert.Equal(0, _telegram.CreateTopicAttempts);

        await Send("/wake", messageId: 7);

        Assert.Equal(TelegramTopics.AssistantTitle, Assert.Single(_telegram.CreatedTopics).Name);
    }

    [Fact]
    public async Task After_a_failed_creation_eager_attempts_wait_for_the_cooldown()
    {
        await LinkAsync();
        _telegram.CreateTopicFailure = new HttpRequestException("down");

        await Send("one");
        await Send("two", messageId: 6);
        await Press(TelegramCallbacks.Refresh);

        Assert.Equal(1, _telegram.CreateTopicAttempts);
        Assert.Equal([Ana, Ana], _relay.Queued);

        _clock.Advance(TelegramTopics.FailureCooldown);
        _telegram.CreateTopicFailure = null;
        await Send("three", messageId: 7);

        Assert.Equal(2, _telegram.CreateTopicAttempts);
        Assert.Single(_telegram.CreatedTopics);
    }

    [Fact]
    public async Task Linking_without_topic_mode_creates_no_topic()
    {
        _telegram.TopicsEnabled = false;
        var code = await new CreateLinkCodeHandler(_db.New(), new FixedSecrets(), _clock).ExecuteAsync(Ct, new CreateLinkCodeRequest(Ana));

        await Send($"/start {code.Code}");

        Assert.Equal(TelegramBotTexts.Linked, Assert.Single(_telegram.Sent).Text);
        Assert.Equal(0, _telegram.CreateTopicAttempts);
    }

    [Fact]
    public async Task Asistente_after_a_failed_eager_attempt_in_the_same_update_does_not_try_again()
    {
        await LinkAsync();
        _telegram.CreateTopicFailure = new HttpRequestException("down");

        await Send("/asistente");

        Assert.Equal(1, _telegram.CreateTopicAttempts);
        Assert.Equal([TelegramBotTexts.AssistantTopicUnavailable], _telegram.Sent.Select(m => m.Text));
    }

    [Fact]
    public async Task Concurrent_asistente_commands_greet_once_in_the_one_topic_they_create()
    {
        await LinkAsync();

        await Task.WhenAll(Send("/asistente"), Send("/asistente", messageId: 6));

        var assistant = Assert.Single(_telegram.CreatedTopics).ThreadId;
        Assert.Single(_telegram.Sent, m => m.Text == TelegramBotTexts.AssistantTopicGreeting);
        Assert.Equal(2, _telegram.Sent.Count(m => m.Text == TelegramBotTexts.AssistantTopicLink($"https://t.me/maiordomus_test_bot/{assistant}")));
    }

    [Fact]
    public async Task The_cooldown_of_the_assistants_topic_does_not_hold_back_project_topics()
    {
        await LinkAsync();
        _telegram.CreateTopicFailure = new HttpRequestException("down");
        await Send("hello");
        _telegram.CreateTopicFailure = null;

        await Press(TelegramCallbacks.OpenProject("desk", Repo));

        Assert.Equal("📁 repo", Assert.Single(_telegram.CreatedTopics).Name);
    }

    [Fact]
    public async Task Two_concurrent_first_updates_create_one_assistant_topic()
    {
        await LinkAsync();

        await Task.WhenAll(Send("hello"), Press(TelegramCallbacks.Refresh));

        Assert.Single(_telegram.CreatedTopics);
        Assert.Single(await _db.AllAsync<TelegramTopic>());
    }

    [Fact]
    public async Task Without_topic_mode_asistente_is_home()
    {
        await LinkAsync();
        _telegram.TopicsEnabled = false;

        await Send("/asistente");

        Assert.Equal(TelegramBotTexts.AssistantMode, _telegram.Sent[^1].Text);
        Assert.Empty(_telegram.CreatedTopics);
    }

    [Fact]
    public async Task Without_topic_mode_the_chat_works_as_one_conversation()
    {
        await LinkAsync();
        _telegram.TopicsEnabled = false;

        await Send("hello");
        await Press(TelegramCallbacks.OpenProject("desk", Repo));

        Assert.Equal([Ana], _relay.Queued);
        Assert.Empty(_telegram.CreatedTopics);
        Assert.Empty(_telegram.InTopics);
        Assert.Equal(TelegramBotTexts.UnknownButton, _telegram.Answers[^1].Text);
    }

    /// <summary>The assistant topic stored for Ana (after a first message created it).</summary>
    private async Task<int> AssistantThreadAsync() =>
        Assert.Single(await _db.AllAsync<TelegramTopic>(), t => t.Key == WorkspaceProjects.AssistantKey).ThreadId;

    [Fact]
    public async Task An_assistant_topic_the_user_deleted_is_created_again_on_the_next_message()
    {
        await LinkAsync();
        await Send("hello");
        var deleted = await AssistantThreadAsync();
        _telegram.GoneTopics.Add(deleted);
        _clock.Advance(TelegramTopics.AliveCheckInterval);

        await Send("again", messageId: 6);

        var recreated = await AssistantThreadAsync();
        Assert.NotEqual(deleted, recreated);
        Assert.Equal(TelegramTopics.AssistantTitle, _telegram.CreatedTopics[^1].Name);
        Assert.Equal([Ana, Ana], _relay.Queued);
    }

    [Fact]
    public async Task The_assistant_topic_is_checked_at_most_once_per_interval()
    {
        await LinkAsync();
        await Send("hello"); // creates it: nothing to check
        var assistant = await AssistantThreadAsync();

        await Send("two", messageId: 6);
        await Send("three", messageId: 7);
        Assert.Equal([(AnaChat, assistant)], _telegram.Reopens);

        _clock.Advance(TelegramTopics.AliveCheckInterval);
        await Send("four", messageId: 8);

        Assert.Equal([(AnaChat, assistant), (AnaChat, assistant)], _telegram.Reopens);
        Assert.Single(_telegram.CreatedTopics);
    }

    [Fact]
    public async Task Closing_the_assistant_topic_reopens_it_at_once_without_a_reply()
    {
        await LinkAsync();
        await Send("hello");
        var assistant = await AssistantThreadAsync();
        var sentBefore = _telegram.Sent.Count;

        await Handler().HandleAsync(new TelegramIncomingMessage(AnaChat, 9, null, IsPrivateChat: true, assistant, IsService: true, TopicClosed: true), Ct);

        Assert.Equal([(AnaChat, assistant)], _telegram.Reopens);
        Assert.Equal(sentBefore, _telegram.Sent.Count);
        Assert.Empty(_relay.Queued.Skip(1));
    }

    [Fact]
    public async Task Closing_a_project_topic_or_another_service_event_reopens_nothing()
    {
        await LinkAsync();
        var project = await OpenRepoAsync();

        await Handler().HandleAsync(new TelegramIncomingMessage(AnaChat, 9, null, IsPrivateChat: true, project, IsService: true, TopicClosed: true), Ct);
        await Handler().HandleAsync(new TelegramIncomingMessage(AnaChat, 10, null, IsPrivateChat: true, project, IsService: true), Ct);

        Assert.Empty(_telegram.Reopens);
    }

    [Fact]
    public async Task Asistente_with_a_deleted_topic_creates_it_again_greets_there_and_links_the_new_one()
    {
        await LinkAsync();
        await Send("hello");
        var deleted = await AssistantThreadAsync();
        _telegram.GoneTopics.Add(deleted);

        await Send("/asistente", messageId: 6); // within the interval: /asistente always checks

        var recreated = await AssistantThreadAsync();
        Assert.NotEqual(deleted, recreated);
        Assert.Equal((recreated, TelegramBotTexts.AssistantTopicGreeting), (_telegram.InTopics[^1].ThreadId!.Value, _telegram.InTopics[^1].Text));
        Assert.Equal(TelegramBotTexts.AssistantTopicLink($"https://t.me/maiordomus_test_bot/{recreated}"), _telegram.Sent[^1].Text);
    }

    [Fact]
    public async Task A_check_recreates_the_assistant_topic_at_most_once_a_day()
    {
        await LinkAsync();
        await Send("hello");
        _telegram.GoneTopics.Add(await AssistantThreadAsync());
        _clock.Advance(TelegramTopics.AliveCheckInterval);
        await Send("two", messageId: 6);
        var recreated = await AssistantThreadAsync();
        _telegram.GoneTopics.Add(recreated); // Telegram wrongly reports the new one gone too

        _clock.Advance(TelegramTopics.AliveCheckInterval);
        await Send("three", messageId: 7);
        Assert.Equal(recreated, await AssistantThreadAsync());
        Assert.Equal(2, _telegram.CreatedTopics.Count);

        _clock.Advance(TelegramTopics.RecreateWindow);
        await Send("four", messageId: 8);
        Assert.Equal(3, _telegram.CreatedTopics.Count);
    }

    [Fact]
    public async Task A_failing_check_keeps_the_stored_topic_and_the_message_goes_on()
    {
        await LinkAsync();
        await Send("hello");
        var assistant = await AssistantThreadAsync();
        _telegram.ReopenFailure = new HttpRequestException("down");

        await Send("again", messageId: 6);

        Assert.Equal(assistant, await AssistantThreadAsync());
        Assert.Single(_telegram.CreatedTopics);
        Assert.Equal([Ana, Ana], _relay.Queued);
    }
}
