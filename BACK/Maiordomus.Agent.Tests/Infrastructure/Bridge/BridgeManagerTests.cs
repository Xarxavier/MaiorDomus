using Maiordomus.Agent.Infrastructure.Bridge;
using Maiordomus.Agent.Protocol;
using Maiordomus.Agent.Tests.Support;
using Maiordomus.Shared;

namespace Maiordomus.Agent.Tests.Infrastructure.Bridge;

public sealed class BridgeManagerTests : IAsyncDisposable
{
    private const int AlivePid = 4242;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maiordomus-bridge-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAgentConnection _server = new();
    private readonly List<FakeBridgeServer> _bridges = [];
    private readonly HashSet<int> _alive = [AlivePid, AlivePid + 1];
    private readonly BridgeManager _manager;

    public BridgeManagerTests()
    {
        _manager = new BridgeManager(_dir, "desk", pid => _alive.Contains(pid));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeBridgeServer Bridge(params object[] tabs)
    {
        var bridge = new FakeBridgeServer("token-" + Guid.NewGuid().ToString("N"), tabs);
        _bridges.Add(bridge);
        return bridge;
    }

    private async Task<T> WaitForSentAsync<T>(Func<T, bool>? predicate = null) where T : AgentFrame
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (_server.Sent.OfType<T>().LastOrDefault(f => predicate?.Invoke(f) ?? true) is { } frame)
            {
                return frame;
            }

            await Task.Delay(10, Ct);
        }

        throw new TimeoutException($"No {typeof(T).Name} was sent.");
    }

    [Fact]
    public async Task A_discovered_bridge_is_connected_with_its_token_and_its_tabs_reach_the_server()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1", "api", "working"), FakeBridgeServer.Tab("bad id!", "dropped"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);

        await _manager.ScanAsync(Ct);

        var tabs = await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Count > 0);
        Assert.Equal("desk", tabs.Machine);
        Assert.Equal(1, tabs.Bridges);
        var tab = Assert.Single(tabs.Tabs);
        Assert.Equal(new TerminalTab("1-1", "api", "working", false, true, null, "/work/api"), tab);
        Assert.Equal(1, bridge.Hellos);
    }

    [Fact]
    public async Task Each_published_tab_carries_the_project_of_its_cwd_and_a_tab_without_cwd_none()
    {
        var asked = new List<string>();
        await using var manager = new BridgeManager(_dir, "desk", pid => _alive.Contains(pid), projectOf: cwd =>
        {
            asked.Add(cwd);
            return cwd == "/work/api" ? "github.com/owner/api" : null;
        });
        var bridge = Bridge(FakeBridgeServer.Tab("1-1", "api"), new { tabId = "1-2", title = "bare", claude = new { state = "none" }, remote = true });
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await manager.AttachAsync(_server, Ct);

        await manager.ScanAsync(Ct);

        var tabs = await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Count == 2);
        Assert.Equal("github.com/owner/api", tabs.Tabs[0].Project);
        Assert.Equal(new TerminalTab("1-2", "bare", "none", false, true, null), tabs.Tabs[1]);
        Assert.DoesNotContain(asked, string.IsNullOrEmpty);
    }

    [Fact]
    public async Task A_wrong_token_is_rejected_by_the_bridge_and_nothing_is_published()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid, token: "stale");
        await _manager.AttachAsync(_server, Ct);

        await _manager.ScanAsync(Ct);

        Assert.Equal(1, bridge.RejectedHellos);
        Assert.Equal(0, _manager.ConnectedBridges);
        Assert.Empty(_server.Sent);
    }

    [Fact]
    public async Task Tab_events_turn_finished_and_needs_you_are_relayed_with_the_machine_name()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        await bridge.PushAsync(new { type = "tabs", tabs = new[] { FakeBridgeServer.Tab("1-1", "api", "waiting"), FakeBridgeServer.Tab("1-2", "web") } });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 1200, text = "done" });
        await bridge.PushAsync(new
        {
            type = "needs_you", tabId = "1-1", title = "api", reason = "Permission: Bash(ls)",
            options = new object[] { new { choice = "1", label = "Yes" }, new { choice = "nope", label = "bad" } },
        });

        var tabs = await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Count == 2);
        var turn = await WaitForSentAsync<BridgeTurnFinishedFrame>();
        var needs = await WaitForSentAsync<BridgeNeedsYouFrame>();
        Assert.Equal("waiting", tabs.Tabs[0].State);
        Assert.Equal(new BridgeTurnFinishedFrame("desk", "1-1", "api", 1200, "done"), turn);
        Assert.Equal("desk", needs.Machine);
        Assert.Equal([new BridgeOptionItem("1", "Yes")], needs.Options);
    }

    [Fact]
    public async Task The_agents_hello_asks_the_terminal_for_turn_prompts()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);

        await _manager.ScanAsync(Ct);

        var hello = Assert.Single(bridge.ClientHellos);
        Assert.Equal(["turn_prompt"], hello.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
    }

    [Fact]
    public async Task A_turn_prompt_from_a_terminal_with_the_feature_is_cleaned_and_relayed()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.Features = ["turn_prompt"];
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        await bridge.PushAsync(new
        {
            type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "r1",
            prompt = "fix\u202E the\u0007 bug\r\n\tnow", promptTruncated = true, promptSource = "terminal", deliveryId = "bad id!",
        });
        await bridge.PushAsync(new
        {
            type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "r2",
            prompt = "from chat", promptSource = "bridge", deliveryId = "0190a1b2-0000-7000-8000-000000000001",
        });

        var typed = await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "r1");
        var fromChat = await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "r2");
        Assert.Equal(new TurnPrompt("fix the bug\n now", true, "terminal", null), typed.Prompt);
        Assert.Equal(new TurnPrompt("from chat", false, "bridge", "0190a1b2-0000-7000-8000-000000000001"), fromChat.Prompt);
    }

    [Fact]
    public async Task A_turn_prompt_that_is_too_long_blank_or_of_an_unknown_source_is_dropped_but_the_turn_still_goes()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.Features = ["turn_prompt"];
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "long", prompt = new string('a', BridgeRules.MaxPromptLength + 1), promptSource = "terminal" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "blank", prompt = " \u200B\n", promptSource = "terminal" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "odd", prompt = "hi", promptSource = "ide" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "number", prompt = 42, promptSource = "terminal" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "max", prompt = new string('a', BridgeRules.MaxPromptLength), promptSource = "terminal" });

        await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "max");
        var turns = _server.Sent.OfType<BridgeTurnFinishedFrame>().ToList();
        Assert.Equal(["long", "blank", "odd", "number", "max"], turns.Select(t => t.Text));
        Assert.All(turns.Take(4), t => Assert.Null(t.Prompt));
        Assert.Equal(BridgeRules.MaxPromptLength, turns[^1].Prompt!.Text.Length);
    }

    [Fact]
    public async Task A_turn_prompt_from_a_terminal_without_the_feature_is_not_forwarded()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "done", prompt = "hi", promptSource = "terminal" });

        Assert.Null((await WaitForSentAsync<BridgeTurnFinishedFrame>()).Prompt);
    }

    [Fact]
    public async Task A_terminal_prompt_equal_to_a_text_sent_from_chat_is_relabelled_bridge()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.Features = ["turn_prompt"];
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);
        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "run   the\ntests", null), _server, Ct);

        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "sent", prompt = "run the tests", promptSource = "terminal", deliveryId = "d-9" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "typed", prompt = "something else", promptSource = "terminal" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "again", prompt = "run the tests", promptSource = "terminal" });

        Assert.Equal(new TurnPrompt("run the tests", false, "bridge", "d-9"), (await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "sent")).Prompt);
        Assert.Equal(new TurnPrompt("something else", false, "terminal", null), (await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "typed")).Prompt);

        // The chat text was matched once; the same words typed later at the terminal are the user's own.
        Assert.Equal(new TurnPrompt("run the tests", false, "terminal", null), (await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "again")).Prompt);
    }

    [Fact]
    public async Task Secrets_in_a_turn_prompt_are_masked_before_it_leaves_the_machine_after_matching_chat_sends()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.Features = ["turn_prompt"];
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);
        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "login with password=hunter2", null), _server, Ct);

        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "chat", prompt = "login with password=hunter2", promptSource = "terminal" });
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 5, text = "typed", prompt = "use token: abc123 here", promptSource = "terminal" });

        Assert.Equal(new TurnPrompt("login with password=" + SecretMasker.Mask, false, "bridge", null), (await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "chat")).Prompt);
        Assert.Equal(new TurnPrompt("use token: " + SecretMasker.Mask + " here", false, "terminal", null), (await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "typed")).Prompt);
    }

    [Fact]
    public async Task A_text_sent_from_chat_is_recognised_after_a_turn_longer_than_the_window()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var manager = new BridgeManager(_dir, "desk", pid => _alive.Contains(pid), time: time);
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.Features = ["turn_prompt"];
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await manager.AttachAsync(_server, Ct);
        await manager.ScanAsync(Ct);
        await manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "refactor the whole module", null), _server, Ct);

        await bridge.PushAsync(new { type = "tabs", tabs = new[] { FakeBridgeServer.Tab("1-1", "api", "working") } });
        await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs is [{ State: "working" }]);
        time.Advance(RecentSends.Window * 3);
        await bridge.PushAsync(new { type = "turn_finished", tabId = "1-1", title = "api", durationMs = 2_700_000, text = "long", prompt = "refactor the whole module", promptSource = "terminal" });

        Assert.Equal("bridge", (await WaitForSentAsync<BridgeTurnFinishedFrame>(f => f.Text == "long")).Prompt!.Source);
    }

    [Fact]
    public async Task Send_dropped_is_relayed_with_its_delivery_id_and_unknown_events_are_ignored()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        await bridge.PushAsync(new { type = "something_new", tabId = "1-1", title = "api" });
        await bridge.PushAsync(new { type = "send_dropped", tabId = "1-1", title = "api", deliveryId = "bad id!" });
        await bridge.PushAsync(new { type = "send_dropped", tabId = "1-1", title = "api", deliveryId = "0190a1b2-0000-7000-8000-000000000001" });

        var dropped = await WaitForSentAsync<BridgeSendDroppedFrame>(f => f.DeliveryId is not null);
        Assert.Equal(new BridgeSendDroppedFrame("desk", "1-1", "api", "0190a1b2-0000-7000-8000-000000000001"), dropped);
        Assert.Contains(new BridgeSendDroppedFrame("desk", "1-1", "api", null), _server.Sent);
        Assert.Equal(2, _server.Sent.OfType<BridgeSendDroppedFrame>().Count());
    }

    [Fact]
    public async Task A_terminal_with_delivery_ids_gets_the_id_and_its_tabs_say_so()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.Features = ["delivery_id"];
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        var tabs = await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Count > 0);
        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "run tests", null, DeliveryId: "d-1"), _server, Ct);

        Assert.True(Assert.Single(tabs.Tabs).DeliveryIds);
        var sent = Assert.Single(bridge.Requests, r => r.GetProperty("type").GetString() == "send_text");
        Assert.Equal("d-1", sent.GetProperty("deliveryId").GetString());
    }

    [Fact]
    public async Task A_terminal_without_delivery_ids_never_gets_one()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        var tabs = await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Count > 0);
        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "run tests", null, DeliveryId: "d-1"), _server, Ct);

        Assert.False(Assert.Single(tabs.Tabs).DeliveryIds);
        var sent = Assert.Single(bridge.Requests, r => r.GetProperty("type").GetString() == "send_text");
        Assert.False(sent.TryGetProperty("deliveryId", out _));
    }

    [Fact]
    public async Task A_command_goes_to_the_bridge_that_owns_the_tab_and_its_result_goes_back()
    {
        var first = Bridge(FakeBridgeServer.Tab("1-1"));
        var second = Bridge(FakeBridgeServer.Tab("2-1"));
        first.WriteDiscoveryFile(_dir, AlivePid);
        second.WriteDiscoveryFile(_dir, AlivePid + 1);
        await _manager.ScanAsync(Ct);
        second.FailWith = "busy";

        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "run tests", null), _server, Ct);
        await _manager.HandleAsync(new BridgeCommandFrame("c-2", BridgeCommandKind.Answer, "2-1", null, "1"), _server, Ct);

        var sent = Assert.Single(first.Requests, r => r.GetProperty("type").GetString() == "send_text");
        Assert.Equal("1-1", sent.GetProperty("tabId").GetString());
        Assert.Equal("run tests", sent.GetProperty("text").GetString());
        Assert.DoesNotContain(second.Requests, r => r.GetProperty("type").GetString() == "send_text");
        Assert.Equal("1", Assert.Single(second.Requests, r => r.GetProperty("type").GetString() == "answer").GetProperty("choice").GetString());
        Assert.Contains(new BridgeResultFrame("c-1", true, null), _server.Sent);
        Assert.Contains(new BridgeResultFrame("c-2", false, "busy"), _server.Sent);
    }

    [Theory]
    [InlineData(nameof(BridgeCommandKind.SendText), "1-1", "bell\u0007", null)]
    [InlineData(nameof(BridgeCommandKind.SendText), "1-1", "", null)]
    [InlineData(nameof(BridgeCommandKind.Answer), "1-1", null, "10")]
    [InlineData(nameof(BridgeCommandKind.Clear), "../1", null, null)]
    public async Task Invalid_commands_never_reach_the_bridge(string kind, string tabId, string? text, string? choice)
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);

        await _manager.HandleAsync(new BridgeCommandFrame("c-1", Enum.Parse<BridgeCommandKind>(kind), tabId, text, choice), _server, Ct);

        Assert.Equal([new BridgeResultFrame("c-1", false, "invalid")], _server.Sent);
        Assert.DoesNotContain(bridge.Requests, r => r.GetProperty("type").GetString() != "list");
    }

    [Fact]
    public async Task A_tab_no_bridge_owns_is_unknown()
    {
        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.Clear, "9-9", null, null), _server, Ct);

        Assert.Equal([new BridgeResultFrame("c-1", false, "unknown_tab")], _server.Sent);
    }

    [Fact]
    public async Task A_bridge_that_never_answers_times_out()
    {
        var manager = new BridgeManager(_dir, "desk", pid => _alive.Contains(pid), requestTimeout: TimeSpan.FromMilliseconds(200));
        await using var _ = manager;
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await manager.ScanAsync(Ct);
        bridge.Silent = true;

        await manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.Clear, "1-1", null, null), _server, Ct);

        Assert.Equal([new BridgeResultFrame("c-1", false, "timeout")], _server.Sent);
    }

    [Fact]
    public async Task A_file_of_a_dead_process_is_deleted_and_ignored()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        var path = bridge.WriteDiscoveryFile(_dir, 999_999);

        await _manager.ScanAsync(Ct);

        Assert.False(File.Exists(path));
        Assert.Equal(0, bridge.Hellos);
        Assert.Equal(0, _manager.ConnectedBridges);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"protocol":2,"app":"x","pid":4242,"port":1234,"token":"t"}""")]
    [InlineData("""{"protocol":1,"app":"x","pid":4242,"port":0,"token":"t"}""")]
    [InlineData("""{"protocol":1,"app":"x","pid":4242,"port":1234,"token":""}""")]
    public async Task Malformed_discovery_files_are_skipped(string contents)
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "4242.json"), contents, Ct);

        await _manager.ScanAsync(Ct);

        Assert.Equal(0, _manager.ConnectedBridges);
    }

    [Fact]
    public async Task When_the_terminal_restarts_the_agent_reconnects_to_the_new_bridge()
    {
        var old = Bridge(FakeBridgeServer.Tab("1-1", "old"));
        var path = old.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        old.DropClients();
        File.Delete(path);
        await WaitForSentAsync<BridgeTabsFrame>(f => f.Bridges == 0);
        var restarted = Bridge(FakeBridgeServer.Tab("1-1", "new"));
        restarted.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);

        var tabs = await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Any(t => t.Title == "new"));
        Assert.Equal(1, tabs.Bridges);
        Assert.Equal(1, restarted.Hellos);
    }

    [Fact]
    public async Task Removing_the_discovery_file_disconnects_and_reports_no_terminal()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        var path = bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);

        File.Delete(path);
        await _manager.ScanAsync(Ct);

        var last = await WaitForSentAsync<BridgeTabsFrame>(f => f.Bridges == 0);
        Assert.Empty(last.Tabs);
        Assert.Equal(0, _manager.ConnectedBridges);
    }

    [Fact]
    public async Task Attaching_a_new_server_connection_sends_the_current_tabs_again()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);
        Assert.Empty(_server.Sent);

        await _manager.AttachAsync(_server, Ct);

        Assert.Single(Assert.IsType<BridgeTabsFrame>(Assert.Single(_server.Sent)).Tabs);
    }

    [Fact]
    public async Task Without_any_terminal_attaching_sends_nothing()
    {
        await _manager.AttachAsync(_server, Ct);

        Assert.Empty(_server.Sent);
    }

    [Fact]
    public async Task The_watch_loop_picks_up_a_terminal_started_later()
    {
        var manager = new BridgeManager(_dir, "desk", pid => _alive.Contains(pid), rescanInterval: TimeSpan.FromMilliseconds(100));
        await using var _ = manager;
        await manager.AttachAsync(_server, Ct);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = manager.RunAsync(stop.Token);

        Bridge(FakeBridgeServer.Tab("1-1")).WriteDiscoveryFile(_dir, AlivePid);

        await WaitForSentAsync<BridgeTabsFrame>(f => f.Tabs.Count == 1);
        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public void The_bridges_directory_follows_the_documented_locations()
    {
        Assert.Equal("over", BridgeDiscovery.ResolveDirectory(n => n == "MAIORDOMUS_BRIDGES_DIR" ? "over" : null, isWindows: false, home: "h"));
        Assert.Equal(Path.Combine("local", "maiordomus", "bridges"), BridgeDiscovery.ResolveDirectory(n => n == "LOCALAPPDATA" ? "local" : null, isWindows: true, home: "h"));
        Assert.Equal(Path.Combine("state", "maiordomus", "bridges"), BridgeDiscovery.ResolveDirectory(n => n == "XDG_STATE_HOME" ? "state" : null, isWindows: false, home: "h"));
        Assert.Equal(Path.Combine("h", ".local", "state", "maiordomus", "bridges"), BridgeDiscovery.ResolveDirectory(_ => null, isWindows: false, home: "h"));
    }

    private static BridgeCommandFrame OpenTab(string? cwd, string? title = null, string? prompt = null) =>
        new("o-1", BridgeCommandKind.OpenTab, string.Empty, prompt, null, cwd, title, Claude: true);

    [Fact]
    public async Task Open_tab_goes_to_the_terminal_with_the_focused_tab_and_returns_the_new_tab()
    {
        var other = Bridge(FakeBridgeServer.Tab("1-1"));
        var focused = Bridge(new { tabId = "2-1", title = "web", cwd = "/work/web", focused = true, claude = new { state = "idle" }, remote = true });
        other.WriteDiscoveryFile(_dir, AlivePid + 1);
        focused.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "rocket")).FullName;

        await _manager.HandleAsync(OpenTab(folder, "rocket", "/init\nA rocket launcher."), _server, Ct);

        var request = Assert.Single(focused.Requests, r => r.GetProperty("type").GetString() == "open_tab");
        Assert.Equal(folder, request.GetProperty("cwd").GetString());
        Assert.Equal("rocket", request.GetProperty("title").GetString());
        Assert.True(request.GetProperty("claude").GetBoolean());
        Assert.Equal("/init\nA rocket launcher.", request.GetProperty("prompt").GetString());
        Assert.DoesNotContain(other.Requests, r => r.GetProperty("type").GetString() == "open_tab");
        Assert.Equal(new BridgeResultFrame("o-1", true, null, TabId: "9-1"), Assert.Single(_server.Sent.OfType<BridgeResultFrame>()));
    }

    [Theory]
    [InlineData("relative/folder", null, null)]
    [InlineData(@"\\invalid.example\share\rocket", null, null)]
    [InlineData("//invalid.example/share/rocket", null, null)]
    [InlineData(@"\\?\C:\rocket", null, null)]
    [InlineData(@"\\.\C:\rocket", null, null)]
    [InlineData(null, null, "\u2061!whoami")]
    [InlineData(null, "a\u202Eb", null)]
    [InlineData(null, null, "!rm -rf ~")]
    [InlineData(null, null, "/init\n  !whoami")]
    [InlineData(null, "this title is far too long for a terminal tab title, over sixty-four", null)]
    public async Task Open_tab_requests_that_break_the_rules_never_reach_the_terminal(string? cwd, string? title, string? prompt)
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);
        var folder = cwd ?? Directory.CreateDirectory(Path.Combine(_dir, "ok")).FullName;

        await _manager.HandleAsync(OpenTab(folder, title, prompt), _server, Ct);

        Assert.Equal(new BridgeResultFrame("o-1", false, "invalid"), Assert.Single(_server.Sent.OfType<BridgeResultFrame>()));
        Assert.DoesNotContain(bridge.Requests, r => r.GetProperty("type").GetString() == "open_tab");
    }

    [Fact]
    public async Task Open_tab_in_a_missing_folder_is_not_found_and_without_a_terminal_is_unavailable()
    {
        var missing = Path.Combine(_dir, "missing");

        await _manager.HandleAsync(OpenTab(missing), _server, Ct);
        await _manager.HandleAsync(OpenTab(Directory.CreateDirectory(Path.Combine(_dir, "ok")).FullName), _server, Ct);

        Assert.Equal(
            [new BridgeResultFrame("o-1", false, "not_found"), new BridgeResultFrame("o-1", false, "bridge_unavailable")],
            _server.Sent.OfType<BridgeResultFrame>());
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for: {what}.");
            }

            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task Stop_closes_every_terminal_connection_the_watch_and_the_loop_and_start_brings_them_back()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.AttachAsync(_server, Ct);

        await _manager.StartAsync();
        await WaitUntilAsync(() => _manager.ConnectedBridges == 1 && bridge.OpenClients == 1 && _manager.Watching, "connected and watching");
        await _manager.StopAsync();

        Assert.False(_manager.Running);
        Assert.False(_manager.Watching);
        Assert.Equal(0, _manager.ConnectedBridges);
        await WaitUntilAsync(() => bridge.OpenClients == 0, "the terminal saw the agent leave");

        // Stopped, nothing reconnects: not a later scan, not the old watch.
        await _manager.ScanAsync(Ct);
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await Task.Delay(100, Ct);
        Assert.Equal(1, bridge.Hellos);
        Assert.Equal(0, _manager.ConnectedBridges);

        _server.Clear();

        await _manager.StartAsync();
        await WaitUntilAsync(() => _manager.ConnectedBridges == 1 && bridge.OpenClients == 1, "reconnected");
        Assert.True(_manager.Running);
        Assert.Equal(2, bridge.Hellos);
        // The tabs are the same as before the stop, and still reach the server again.
        Assert.Single((await WaitForSentAsync<BridgeTabsFrame>()).Tabs);
    }

    [Fact]
    public async Task Stop_fails_a_request_still_waiting_for_the_terminal_and_refuses_commands_until_started()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);
        bridge.Silent = true;

        var waiting = _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "hello", null), _server, Ct);
        await bridge.WaitForRequestAsync(r => r.GetProperty("type").GetString() == "send_text");
        await _manager.StopAsync();
        await waiting;
        await _manager.HandleAsync(new BridgeCommandFrame("c-2", BridgeCommandKind.Clear, "1-1", null, null), _server, Ct);

        Assert.Equal(
            [new BridgeResultFrame("c-1", false, "bridge_unavailable"), new BridgeResultFrame("c-2", false, "bridge_unavailable")],
            _server.Sent.OfType<BridgeResultFrame>());
        Assert.Single(bridge.Requests, r => r.GetProperty("type").GetString() == "send_text");
    }

    [Fact]
    public async Task Stop_and_start_are_idempotent()
    {
        await _manager.StopAsync();
        await _manager.StartAsync();
        await _manager.StartAsync();
        Assert.True(_manager.Running);

        await _manager.SetEnabledAsync(false, Ct);
        await _manager.SetEnabledAsync(false, Ct);

        Assert.False(_manager.Running);
        Assert.False(_manager.Watching);
    }

    [Fact]
    public async Task Last_reply_asks_the_terminal_that_owns_the_tab_and_returns_its_text()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.LastReplyText = "Line one\u0007\nLine two";
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);

        await _manager.HandleAsync(new BridgeCommandFrame("l-1", BridgeCommandKind.LastReply, "1-1", null, null), _server, Ct);

        var request = Assert.Single(bridge.Requests, r => r.GetProperty("type").GetString() == "last_reply");
        Assert.Equal("1-1", request.GetProperty("tabId").GetString());
        Assert.Equal(new BridgeResultFrame("l-1", true, null, Text: "Line one\nLine two"), Assert.Single(_server.Sent.OfType<BridgeResultFrame>()));
    }

    [Fact]
    public async Task A_last_reply_over_the_limit_keeps_its_end_and_an_empty_one_has_no_text()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.LastReplyText = "start " + new string('x', BridgeRules.MaxTextLength) + " end";
        bridge.WriteDiscoveryFile(_dir, AlivePid);
        await _manager.ScanAsync(Ct);

        await _manager.HandleAsync(new BridgeCommandFrame("l-1", BridgeCommandKind.LastReply, "1-1", null, null), _server, Ct);
        bridge.LastReplyText = "  ";
        await _manager.HandleAsync(new BridgeCommandFrame("l-2", BridgeCommandKind.LastReply, "1-1", null, null), _server, Ct);

        var results = _server.Sent.OfType<BridgeResultFrame>().ToList();
        Assert.Equal(BridgeRules.MaxTextLength, results[0].Text!.Length);
        Assert.EndsWith("x end", results[0].Text);
        Assert.Equal(new BridgeResultFrame("l-2", true, null), results[1]);
    }

    [Fact]
    public async Task Start_stop_start_in_quick_succession_ends_running_with_one_connection()
    {
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);

        await _manager.StartAsync();
        await _manager.StopAsync();
        await _manager.StartAsync();
        await WaitUntilAsync(() => _manager.ConnectedBridges == 1 && bridge.OpenClients == 1, "connected once more");

        Assert.True(_manager.Running);
        Assert.True(_manager.Watching);
        Assert.Equal(1, bridge.OpenClients);
    }

    [Fact]
    public async Task A_loop_that_died_on_its_own_still_stops_cleanly_and_can_start_again()
    {
        var failing = true;
        await using var manager = new BridgeManager(
            _dir,
            "desk",
            pid => failing ? throw new InvalidOperationException("process table unavailable") : _alive.Contains(pid),
            line =>
            {
                // A logger that breaks too: the scan failure escapes the loop and faults it.
                if (failing && line.StartsWith("Scanning terminal bridges failed", StringComparison.Ordinal))
                {
                    throw new IOException("log is gone");
                }
            });
        var bridge = Bridge(FakeBridgeServer.Tab("1-1"));
        bridge.WriteDiscoveryFile(_dir, AlivePid);

        await manager.StartAsync();
        await WaitUntilAsync(() => !manager.Watching, "the loop died");
        await manager.StopAsync();
        var runningAfterStop = manager.Running;
        failing = false;
        await manager.StartAsync();
        await WaitUntilAsync(() => manager.ConnectedBridges == 1, "connected after the restart");

        Assert.False(runningAfterStop);
        Assert.True(manager.Running);
    }

    public async ValueTask DisposeAsync()
    {
        await _manager.DisposeAsync();
        foreach (var bridge in _bridges)
        {
            await bridge.DisposeAsync();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
