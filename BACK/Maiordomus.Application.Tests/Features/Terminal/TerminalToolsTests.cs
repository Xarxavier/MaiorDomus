using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Features.McpTools;
using Maiordomus.Application.Tests.Features.Telegram;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Mcp.Tools;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Terminal;

/// <summary>
/// The terminal MCP tools end to end over fakes: a tool call creates a pending action and a Telegram
/// confirmation; only the owner's ✅ runs it through the agent relay, ❌ or expiry drop it.
/// </summary>
public class TerminalToolsTests
{
    private const long AnaChat = 100;
    private const long BobChat = 200;
    private const string Url = "https://github.com/acme/rocket";
    private const string ClonePath = "/srv/dev/github/acme/rocket";
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private static readonly MachinePresence Desk = new("desk", true, TestClock.DefaultStart, "0.3.0", true,
        [new BridgeTab("12-1", "api", BridgeTabState.Idle, true, true, null, "/srv/dev/api")]);
    private static readonly MachinePresence Laptop = new("laptop", true, TestClock.DefaultStart, "0.3.0", true, [new BridgeTab("7-1", "web", BridgeTabState.Working, false, true, null)]);
    private static readonly MachinePresence Server = new("server", true, TestClock.DefaultStart, "0.3.0", false, []);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();
    private readonly TerminalActions _actions;

    public TerminalToolsTests()
    {
        _actions = TelegramUpdateHandlerTests.Terminal(_db, _clock, _telegram, _relay);
        _relay.Machines[Ana] = [Desk];
        _relay.Machines[Bob] = [new MachinePresence("bobsbox", true, TestClock.DefaultStart, null, true, [])];
        _relay.Results[BridgeCommandKind.ResolveClone] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Path: ClonePath);
        _relay.Results[BridgeCommandKind.Clone] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Path: ClonePath);
        _relay.Results[BridgeCommandKind.OpenTab] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, TabId: "12-9");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TerminalTools Tools(Guid user) => new(_actions, ToolUser.For(user));

    private TelegramUpdateHandler Handler() =>
        new(
            new ResolveTelegramChatHandler(_db.New()),
            new LinkTelegramChatHandler(_db.New(), _clock),
            new ReceiveInboundMessageHandler(_db.New(), _clock),
            new ResetConversationHandler(_db.New(), _clock),
            _relay,
            _telegram,
            TelegramUpdateHandlerTests.Workspace(_db, _clock, _telegram, _relay),
            _actions,
            Options.Create(new AppOptions()),
            NullLogger<TelegramUpdateHandler>.Instance);

    private Task LinkAsync() =>
        _db.AddAsync(
            new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart },
            new TelegramLink { UserId = Bob, ChatId = BobChat, LinkedAt = TestClock.DefaultStart });

    private Task Press(string data, long chat = AnaChat) =>
        Handler().HandleCallbackAsync(new TelegramIncomingCallback("cb-1", chat, data, IsPrivateChat: true), Ct);

    /// <summary>Waits until the background execution posted its result to the chat.</summary>
    private async Task<string> WaitForChatAsync(long chat, Func<string, bool> match)
    {
        for (var i = 0; i < 500; i++)
        {
            lock (_telegram.Sent)
            {
                if (_telegram.Sent.LastOrDefault(m => m.ChatId == chat && match(m.Text)) is { Text: { } text })
                {
                    return text;
                }
            }

            await Task.Delay(10, Ct);
        }

        throw new TimeoutException("No such chat message.");
    }

    [Fact]
    public async Task Opening_a_tab_waits_for_a_confirmation_in_the_owners_chat_with_buttons()
    {
        await LinkAsync();

        var result = await Tools(Ana).OpenTabAsync("/srv/dev/rocket", "/init\nA rocket launcher app.", title: "rocket", ct: Ct);

        Assert.Equal(TerminalActionResponse.AwaitingConfirmation, result.Status);
        Assert.Equal("desk", result.Machine);
        Assert.Matches("^[0-9a-f]{12}$", result.Id);
        Assert.Empty(_relay.Requests);
        var (chat, _, text, keyboard) = Assert.Single(_telegram.WithKeyboard);
        Assert.Equal(AnaChat, chat);
        Assert.Contains("PC: desk", text);
        Assert.Contains("Folder: /srv/dev/rocket", text);
        Assert.Contains("Tab: rocket", text);
        Assert.Contains("│ /init", text);
        Assert.Contains("│ A rocket launcher app.", text);
        var row = Assert.Single(keyboard.Rows);
        Assert.Equal([new TelegramButton("✅ Hacer", $"ok:{result.Id}"), new TelegramButton("❌ Cancelar", $"no:{result.Id}")], row);
    }

    [Fact]
    public async Task Confirming_runs_the_action_on_the_agent_and_posts_the_result()
    {
        await LinkAsync();
        var result = await Tools(Ana).OpenTabAsync("/srv/dev/rocket", "/init", ct: Ct);

        await Press($"ok:{result.Id}");

        Assert.Contains("Opened a Claude tab in /srv/dev/rocket on desk", await WaitForChatAsync(AnaChat, t => t.StartsWith('✅')));
        var (user, machine, command, _) = Assert.Single(_relay.Requests);
        Assert.Equal((Ana, "desk"), (user, machine));
        Assert.Equal(BridgeCommand.OpenTab("/srv/dev/rocket", null, "/init"), command);
        Assert.Equal(0, _actions.PendingCount);
    }

    [Fact]
    public async Task Cancelling_runs_nothing_and_the_key_is_spent()
    {
        await LinkAsync();
        var result = await Tools(Ana).SendAsync("12-1", "run the tests", ct: Ct);

        await Press($"no:{result.Id}");
        await Press($"ok:{result.Id}");

        Assert.Equal(["Cancelled. Nothing was done.", "This request is no longer valid."], _telegram.Answers.Select(a => a.Text));
        Assert.Empty(_relay.Requests);
    }

    [Fact]
    public async Task An_expired_request_is_never_run()
    {
        await LinkAsync();
        var result = await Tools(Ana).OpenTabAsync("/srv/dev/rocket", ct: Ct);

        _clock.Advance(TerminalActions.ConfirmationWindow);
        await Press($"ok:{result.Id}");

        Assert.Equal("This request expired. Nothing was done.", Assert.Single(_telegram.Answers).Text);
        Assert.Empty(_relay.Requests);
    }

    [Fact]
    public async Task Only_the_owners_chat_can_confirm()
    {
        await LinkAsync();
        var result = await Tools(Ana).OpenTabAsync("/srv/dev/rocket", ct: Ct);

        await Press($"ok:{result.Id}", chat: BobChat);

        Assert.Equal("This request is no longer valid.", Assert.Single(_telegram.Answers).Text);
        Assert.Empty(_relay.Requests);
        Assert.Equal(1, _actions.PendingCount);
        // The owner can still confirm it.
        await Press($"ok:{result.Id}");
        await WaitForChatAsync(AnaChat, t => t.StartsWith('✅'));
        Assert.Single(_relay.Requests);
    }

    [Fact]
    public async Task Without_a_linked_chat_nothing_is_pending()
    {
        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", ct: Ct));

        Assert.Equal(ErrorCodes.TerminalConfirmationUnavailable, error.Message);
        Assert.Equal(0, _actions.PendingCount);
    }

    [Fact]
    public async Task Clone_shows_the_agents_destination_then_clones_and_opens_claude_there()
    {
        await LinkAsync();

        var result = await Tools(Ana).CloneAsync(Url, open: true, prompt: "/init\nWe are building a rocket launcher.", ct: Ct);

        Assert.Equal(TerminalActionResponse.AwaitingConfirmation, result.Status);
        Assert.Equal(ClonePath, result.Path);
        var resolve = Assert.Single(_relay.Requests);
        Assert.Equal(BridgeCommand.ResolveClone(Url), resolve.Command);
        var text = Assert.Single(_telegram.WithKeyboard).Text;
        // Links in a confirmation are inert: it quotes what Claude asked for, which may come from someone else's text.
        Assert.Contains("Repository: hxxps[:]//github[.]com/acme/rocket", text);
        Assert.DoesNotContain(Url, text);
        Assert.Contains($"Into: {ClonePath}", text);
        Assert.Contains("│ We are building a rocket launcher.", text);

        await Press($"ok:{result.Id}");

        var posted = await WaitForChatAsync(AnaChat, t => t.Contains("Opened", StringComparison.Ordinal));
        Assert.Contains($"Cloned {Url} into {ClonePath} on desk", posted);
        Assert.Equal(
            [BridgeCommand.ResolveClone(Url), BridgeCommand.CloneRepository(Url), BridgeCommand.OpenTab(ClonePath, null, "/init\nWe are building a rocket launcher.")],
            _relay.Requests.Select(r => r.Command));
    }

    [Fact]
    public async Task Clone_into_a_taken_folder_returns_its_path_and_asks_nothing()
    {
        await LinkAsync();
        _relay.Results[BridgeCommandKind.ResolveClone] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Path: ClonePath, Exists: true);

        var result = await Tools(Ana).CloneAsync(Url, ct: Ct);

        Assert.Equal(new TerminalActionResponse(TerminalActionResponse.AlreadyExists, "desk", Path: ClonePath, Code: ErrorCodes.RepoAlreadyExists), result);
        Assert.Empty(_telegram.WithKeyboard);
        Assert.Equal(0, _actions.PendingCount);
    }

    [Fact]
    public async Task A_failed_clone_is_reported_and_nothing_is_opened()
    {
        await LinkAsync();
        _relay.Results[BridgeCommandKind.Clone] = BridgeCommandResult.Failed("clone_failed");
        var result = await Tools(Ana).CloneAsync(Url, open: true, ct: Ct);

        await Press($"ok:{result.Id}");

        Assert.Contains("git could not clone it", await WaitForChatAsync(AnaChat, t => t.StartsWith('❌')));
        Assert.DoesNotContain(_relay.Requests, r => r.Command.Kind == BridgeCommandKind.OpenTab);
    }

    [Theory]
    [InlineData("http://github.com/acme/rocket")]
    [InlineData("https://user:secret@example.com/acme/rocket")]
    [InlineData("https://github.com/acme/rocket?ref=x")]
    [InlineData("https://github.com/acme/rocket#readme")]
    [InlineData("https://github.com/acme/../../etc")]
    [InlineData("https://github.com/-u/rocket")]
    [InlineData("https://github.com:8443/acme/rocket")]
    [InlineData("https://github.com/rocket")]
    [InlineData("ssh://git@example.com/acme/rocket")]
    [InlineData("https://github.com/acme/rocket%2F..")]
    public async Task Clone_refuses_urls_that_are_not_plain_https(string url)
    {
        await LinkAsync();

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).CloneAsync(url, ct: Ct));

        Assert.Equal(ErrorCodes.RepoUrlInvalid, error.Message);
        Assert.Empty(_relay.Requests);
    }

    [Fact]
    public async Task Prompts_follow_the_work_mode_rules()
    {
        await LinkAsync();

        var shell = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", "/init\n ​!rm -rf ~", ct: Ct));
        var tooLong = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).SendAsync("12-1", new string('x', BridgeRules.MaxTextLength + 1), ct: Ct));

        Assert.Equal(ErrorCodes.TerminalShellModeNotAllowed, shell.Message);
        Assert.Equal(ErrorCodes.TerminalRequestTooLong, tooLong.Message);
        Assert.Empty(_telegram.WithKeyboard);
    }

    [Fact]
    public async Task Titles_over_64_characters_and_bad_paths_are_refused()
    {
        await LinkAsync();

        var title = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", title: new string('t', 65), ct: Ct));
        var path = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("--upload-pack=evil", ct: Ct));

        Assert.Equal(ErrorCodes.TerminalTitleInvalid, title.Message);
        Assert.Equal(ErrorCodes.TerminalPathInvalid, path.Message);
    }

    [Fact]
    public async Task Send_needs_a_tab_of_that_machine()
    {
        await LinkAsync();

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).SendAsync("99-1", "hi", ct: Ct));

        Assert.Equal(ErrorCodes.TerminalTabNotFound, error.Message);
    }

    [Fact]
    public async Task The_selected_online_machine_is_the_default()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Laptop];
        await new SaveSelectionHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveSelectionRequest(Ana, WorkspaceMode.Assistant, "laptop", null));

        var result = await Tools(Ana).OpenTabAsync("/srv/dev/rocket", ct: Ct);

        Assert.Equal("laptop", result.Machine);
    }

    [Fact]
    public async Task Without_a_selection_the_only_machine_with_a_terminal_is_the_default()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Server];

        var result = await Tools(Ana).OpenTabAsync("/srv/dev/rocket", ct: Ct);

        Assert.Equal("desk", result.Machine);
    }

    [Fact]
    public async Task Several_machines_with_a_terminal_and_no_selection_is_ambiguous()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Laptop];

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", ct: Ct));

        Assert.Equal(ErrorCodes.TerminalNoMachine, error.Message);
    }

    [Fact]
    public async Task A_named_machine_must_be_the_users_own_and_have_a_terminal()
    {
        await LinkAsync();
        _relay.Machines[Ana] = [Desk, Server];

        var foreign = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/x", machine: "bobsbox", ct: Ct));
        var noTerminal = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/x", machine: "server", ct: Ct));
        var named = await Tools(Ana).OpenTabAsync("/x", machine: "DESK", ct: Ct);

        Assert.Equal(ErrorCodes.TerminalMachineNotFound, foreign.Message);
        Assert.Equal(ErrorCodes.TerminalNoTerminal, noTerminal.Message);
        Assert.Equal("desk", named.Machine);
    }

    [Fact]
    public async Task Terminal_tabs_lists_only_the_users_machines_with_working_directories()
    {
        await new SaveSelectionHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveSelectionRequest(Ana, WorkspaceMode.Work, "desk", "12-1"));

        var result = await Tools(Ana).TabsAsync(ct: Ct);

        var machine = Assert.Single(result.Machines);
        Assert.Equal(new TerminalMachineItem("desk", true, true, true, machine.Tabs), machine);
        Assert.Equal(new TerminalTabItem("12-1", "api", "idle", true, true, "/srv/dev/api", null), Assert.Single(machine.Tabs));
        Assert.Equal(ErrorCodes.TerminalMachineNotFound, (await Assert.ThrowsAsync<McpException>(() => Tools(Ana).TabsAsync("bobsbox", Ct))).Message);
    }

    /// <summary>A valid clone URL of exactly <paramref name="length"/> characters (segments of at most 100).</summary>
    private static string LongUrl(int length)
    {
        var url = "https://example.com/acme";
        while (url.Length < length)
        {
            url += "/" + new string('r', Math.Min(100, length - url.Length - 1));
        }

        return url;
    }

    [Fact]
    public async Task A_huge_clone_request_still_shows_the_whole_prompt_and_the_footer()
    {
        await LinkAsync();
        var url = LongUrl(2039);
        var path = "/srv/" + new string('p', BridgeRules.MaxPathLength - 5);
        _relay.Results[BridgeCommandKind.ResolveClone] = new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Path: path);
        var promptLines = Enumerable.Range(1, 30).Select(i => $"line {i:00} of the brief for the new project").ToArray();

        await Tools(Ana).CloneAsync(url, open: true, prompt: string.Join('\n', promptLines), title: new string('t', 64), ct: Ct);

        var text = Assert.Single(_telegram.WithKeyboard).Text;
        Assert.True(text.Length <= TelegramText.MaxLength, $"{text.Length} characters");
        Assert.EndsWith("Nothing happens unless you confirm. This request expires in 10 minutes.", text);
        Assert.Contains("PC: desk", text);
        Assert.Contains("(2039 characters)", text);
        Assert.Contains($"({BridgeRules.MaxPathLength} characters)", text);
        Assert.All(text.Split('\n').Where(l => l.StartsWith("Repository: ", StringComparison.Ordinal) || l.StartsWith("Into: ", StringComparison.Ordinal)),
            l => Assert.True(l.Length <= 320, l));
        Assert.All(promptLines, l => Assert.Contains("│ " + l, text));
        Assert.DoesNotContain("not shown", text);
    }

    [Fact]
    public async Task A_prompt_too_long_to_show_in_full_is_refused_and_nothing_is_pending()
    {
        await LinkAsync();

        var tooLong = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", new string('x', TerminalActions.MaxPromptLength + 1), ct: Ct));
        // Under the character cap, but each of the many short lines costs a "│ " prefix in the message.
        var manyLines = string.Join('\n', Enumerable.Repeat("ab", 900));
        var tooTall = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).CloneAsync(LongUrl(2039), open: true, prompt: manyLines, ct: Ct));
        var send = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).SendAsync("12-1", new string('y', TerminalActions.MaxPromptLength + 1), ct: Ct));

        Assert.Equal(ErrorCodes.TerminalRequestTooLong, tooLong.Message);
        Assert.Equal(ErrorCodes.TerminalRequestTooLong, tooTall.Message);
        Assert.Equal(ErrorCodes.TerminalRequestTooLong, send.Message);
        Assert.Empty(_telegram.WithKeyboard);
        Assert.Equal(0, _actions.PendingCount);
    }

    [Fact]
    public async Task A_prompt_at_the_cap_is_shown_complete()
    {
        await LinkAsync();
        var prompt = new string('z', TerminalActions.MaxPromptLength);

        await Tools(Ana).OpenTabAsync("/srv/dev/rocket", prompt, title: new string('t', 64), ct: Ct);

        var text = Assert.Single(_telegram.WithKeyboard).Text;
        Assert.Contains("│ " + prompt, text);
        Assert.True(text.Length <= TelegramText.MaxLength);
    }

    [Fact]
    public void A_preview_that_does_not_fit_shows_the_beginning_of_a_long_first_line_and_says_what_is_hidden()
    {
        var text = new string('a', 5000) + "\nsecond\nthird";

        var (preview, complete) = TerminalActions.Preview(text, 1000);

        Assert.False(complete);
        Assert.True(preview.Length <= 1000, $"{preview.Length}");
        Assert.StartsWith("│ " + new string('a', 500), preview);
        Assert.Contains("2 more line(s) not shown", preview);
        Assert.Contains("5013 characters in all", preview);
    }

    [Fact]
    public void A_preview_that_does_not_fit_shows_whole_lines_then_the_note()
    {
        var text = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"line {i}"));

        var (preview, complete) = TerminalActions.Preview(text, 200);

        Assert.False(complete);
        Assert.True(preview.Length <= 200);
        Assert.Contains("│ line 1\n", preview);
        Assert.Matches(@"│ … \(\d+ more line\(s\) not shown, \d+ characters in all\)$", preview);
    }

    [Fact]
    public async Task The_telegram_confirmation_never_cuts_a_message_it_cannot_show_whole()
    {
        await LinkAsync();
        var confirmations = new TelegramTerminalConfirmations(_telegram, TelegramUpdateHandlerTests.Scopes(_db, _clock));

        var error = await Assert.ThrowsAsync<BusinessException>(() => confirmations.AskAsync(Ana, "0123456789ab", new string('x', TelegramText.MaxLength + 1), Ct));

        Assert.Equal(ErrorCodes.TerminalRequestTooLong, error.Code);
        Assert.Empty(_telegram.WithKeyboard);
    }

    [Theory]
    [InlineData(@"\\host\share\rocket")]
    [InlineData("//host/share/rocket")]
    [InlineData(@"\\?\C:\rocket")]
    [InlineData(@"\\.\pipe\rocket")]
    [InlineData("dev/rocket")]
    [InlineData("C:rocket")]
    public async Task Open_tab_refuses_network_device_and_relative_paths_before_anything_is_pending(string path)
    {
        await LinkAsync();

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync(path, ct: Ct));

        Assert.Equal(ErrorCodes.TerminalPathInvalid, error.Message);
        Assert.Empty(_telegram.WithKeyboard);
        Assert.Equal(0, _actions.PendingCount);
    }

    [Fact]
    public async Task Open_tab_accepts_a_windows_folder()
    {
        await LinkAsync();

        var result = await Tools(Ana).OpenTabAsync(@"D:\work\rocket", ct: Ct);

        Assert.Equal(TerminalActionResponse.AwaitingConfirmation, result.Status);
    }

    [Fact]
    public async Task Invisible_format_characters_are_refused_in_prompts_texts_and_titles()
    {
        await LinkAsync();

        var shell = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", "\u2061!rm -rf ~", ct: Ct));
        var bidi = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).SendAsync("12-1", "safe \u202Etxt.exe", ct: Ct));
        var title = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/rocket", title: "a\u202Eb", ct: Ct));

        Assert.Equal(ErrorCodes.TerminalShellModeNotAllowed, shell.Message);
        Assert.Equal(ErrorCodes.TerminalTextInvalid, bidi.Message);
        Assert.Equal(ErrorCodes.TerminalTitleInvalid, title.Message);
        Assert.Empty(_telegram.WithKeyboard);
    }

    [Theory]
    [InlineData("https://g\u0456thub.com/acme/rocket")]
    [InlineData("https://github.com/acme/rocket.")]
    [InlineData("https://github.com/.../rocket")]
    [InlineData("https://github.com/acme/rocket..git")]
    public async Task Clone_refuses_look_alike_hosts_and_segments_windows_would_rename(string url)
    {
        await LinkAsync();

        var error = await Assert.ThrowsAsync<McpException>(() => Tools(Ana).CloneAsync(url, ct: Ct));

        Assert.Equal(ErrorCodes.RepoUrlInvalid, error.Message);
        Assert.Empty(_relay.Requests);
    }

    [Fact]
    public async Task With_work_off_or_asleep_every_terminal_tool_refuses_with_msnWorkDisabled_and_nothing_reaches_the_agent()
    {
        await LinkAsync();
        await new Maiordomus.Application.Features.Workspace.SetWorkEnabled.SetWorkEnabledHandler(_db.New(), _clock)
            .ExecuteAsync(Ct, new Maiordomus.Application.Features.Workspace.SetWorkEnabled.SetWorkEnabledRequest(Ana, Enabled: false));
        await new Maiordomus.Application.Features.Workspace.SetAsleep.SetAsleepHandler(_db.New(), _clock)
            .ExecuteAsync(Ct, new Maiordomus.Application.Features.Workspace.SetAsleep.SetAsleepRequest(Bob, Asleep: true));

        var errors = new[]
        {
            await Assert.ThrowsAsync<McpException>(() => Tools(Ana).TabsAsync(ct: Ct)),
            await Assert.ThrowsAsync<McpException>(() => Tools(Ana).CloneAsync(Url, ct: Ct)),
            await Assert.ThrowsAsync<McpException>(() => Tools(Ana).OpenTabAsync("/srv/dev/api", ct: Ct)),
            await Assert.ThrowsAsync<McpException>(() => Tools(Ana).SendAsync("12-1", "hello", ct: Ct)),
            await Assert.ThrowsAsync<McpException>(() => Tools(Bob).TabsAsync(ct: Ct)),
        };

        Assert.All(errors, e => Assert.Equal(ErrorCodes.WorkDisabled, e.Message));
        Assert.Empty(_relay.Requests);
        Assert.Equal(0, _actions.PendingCount);
        Assert.Empty(_telegram.Sent);
    }
}
