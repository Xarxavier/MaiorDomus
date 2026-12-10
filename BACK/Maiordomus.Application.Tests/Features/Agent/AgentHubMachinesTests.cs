using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>Several machines per user, prompt routing between them, and the terminal bridge frames.</summary>
public class AgentHubMachinesTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeChannel _channel = new();
    private readonly RecordingEvents _events = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubMachinesTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddSingleton<IWorkspaceEvents>(_events);
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, new CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<FakeSocket> ConnectAsync(Guid user, string? machine, Guid? token = null)
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(user, token ?? Guid.NewGuid(), machine, socket, Ct);
        return socket;
    }

    private Task FrameAsync(Guid user, FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(user, socket, JsonSerializer.Serialize(frame), Ct);

    private async Task<ReceiveInboundMessageResponse> QueueAsync(Guid user, string text)
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result;
    }

    private async Task SelectAsync(Guid user, string machine)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISaveSelectionHandler>().ExecuteAsync(Ct, new SaveSelectionRequest(user, WorkspaceMode.Assistant, machine, null));
    }

    private static object Tabs(params object[] tabs) => new { type = "bridge_tabs", machine = "ignored", tabs };

    private static object Tab(string tabId, string title = "api", string state = "idle") =>
        new { tabId, title, cwd = "/somewhere", focused = false, claude = new { state, sessionId = (string?)null, reason = (string?)null }, remote = true };

    private static IEnumerable<string?> Types(FakeSocket socket) => socket.Frames.Select(f => f.GetProperty("type").GetString());

    [Fact]
    public async Task Machines_with_different_names_stay_connected_together()
    {
        var desk = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");

        Assert.Null(desk.ClosedWith);
        Assert.Null(laptop.ClosedWith);
        Assert.Equal(["desk", "laptop"], _hub.GetMachines(Ana).Select(m => m.Name));
        Assert.All(_hub.GetMachines(Ana), m => Assert.True(m.Online));
        Assert.Empty(_hub.GetMachines(Bob));
    }

    [Fact]
    public async Task A_new_connection_with_the_same_machine_name_replaces_the_old_one()
    {
        var old = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");
        var current = await ConnectAsync(Ana, "desk");

        Assert.Equal(AgentHub.ReplacedReason, old.ClosedWith);
        Assert.Null(laptop.ClosedWith);
        Assert.Null(current.ClosedWith);
        Assert.Equal(2, _hub.GetMachines(Ana).Count);
    }

    [Fact]
    public async Task Hello_with_a_machine_name_renames_the_connection_and_replaces_that_machine()
    {
        var named = await ConnectAsync(Ana, "desk");
        var unnamed = await ConnectAsync(Ana, null);

        await FrameAsync(Ana, unnamed, new { type = "hello", agentVersion = "0.2.0", claudeVersion = "2", machine = "desk" });

        Assert.Equal(AgentHub.ReplacedReason, named.ClosedWith);
        var machine = Assert.Single(_hub.GetMachines(Ana), m => m.Online);
        Assert.Equal("desk", machine.Name);
        Assert.Equal("0.2.0", machine.AgentVersion);
    }

    [Fact]
    public async Task An_invalid_machine_name_counts_as_default()
    {
        await ConnectAsync(Ana, "bad name/with spaces");

        Assert.Equal(BridgeRules.DefaultMachine, Assert.Single(_hub.GetMachines(Ana)).Name);
    }

    [Fact]
    public async Task A_disconnected_machine_stays_listed_offline()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await ConnectAsync(Ana, "laptop");
        _clock.Advance(TimeSpan.FromMinutes(5));

        await _hub.DisconnectAsync(Ana, desk);

        var offline = Assert.Single(_hub.GetMachines(Ana), m => !m.Online);
        Assert.Equal("desk", offline.Name);
        Assert.Equal(_clock.GetUtcNow(), offline.LastSeenAt);
        Assert.True(_hub.GetPresence(Ana).Online);
    }

    [Fact]
    public async Task Prompts_go_to_the_selected_machine_when_it_is_online()
    {
        var desk = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");
        await SelectAsync(Ana, "laptop");
        await QueueAsync(Ana, "hi");

        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.Empty(desk.Frames);
        Assert.Equal(["prompt"], Types(laptop));
    }

    [Fact]
    public async Task Prompts_go_to_another_machine_when_the_selected_one_is_offline()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await SelectAsync(Ana, "laptop");
        await QueueAsync(Ana, "hi");

        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.Equal(["prompt"], Types(desk));
    }

    [Fact]
    public async Task Another_machine_connecting_does_not_resend_the_prompt_in_flight()
    {
        await QueueAsync(Ana, "hi");
        var desk = await ConnectAsync(Ana, "desk");

        var laptop = await ConnectAsync(Ana, "laptop");

        Assert.Single(desk.Frames);
        Assert.Empty(laptop.Frames);
    }

    [Fact]
    public async Task When_the_machine_carrying_the_prompt_leaves_another_machine_gets_it()
    {
        var queued = await QueueAsync(Ana, "hi");
        var desk = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");

        await _hub.DisconnectAsync(Ana, desk);

        var prompt = Assert.Single(laptop.Frames);
        Assert.Equal(queued.MessageId.ToString(), prompt.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Reset_reaches_every_machine()
    {
        var desk = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");

        await _hub.ResetAsync(Ana, Guid.NewGuid(), Ct);

        Assert.Equal(["reset"], Types(desk));
        Assert.Equal(["reset"], Types(laptop));
    }

    [Fact]
    public async Task Bridge_tabs_are_kept_per_machine_cut_to_the_limits_and_attributed_to_the_socket()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await ConnectAsync(Ana, "laptop");

        await FrameAsync(Ana, desk, Tabs(
            Tab("12-1", "api", "working"),
            Tab("bad id!", "dropped"),
            Tab("12-2", new string('t', 500), "waiting"),
            Tab("12-1", "duplicate")));

        var machines = _hub.GetMachines(Ana);
        var deskState = Assert.Single(machines, m => m.Name == "desk");
        Assert.True(deskState.BridgeAvailable);
        Assert.Equal(["12-1", "12-2"], deskState.Tabs.Select(t => t.TabId));
        Assert.Equal(BridgeTabState.Working, deskState.Tabs[0].State);
        Assert.Equal(BridgeRules.MaxTitleLength, deskState.Tabs[1].Title.Length);
        Assert.False(Assert.Single(machines, m => m.Name == "laptop").BridgeAvailable);
        Assert.Contains(Ana, _events.Changed);
    }

    [Fact]
    public async Task A_machine_reporting_no_bridges_left_no_longer_offers_a_terminal()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));

        await FrameAsync(Ana, desk, new { type = "bridge_tabs", machine = "desk", bridges = 0, tabs = Array.Empty<object>() });

        Assert.False(Assert.Single(_hub.GetMachines(Ana)).BridgeAvailable);
        Assert.Equal(BridgeCommandOutcome.NoBridge, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct));
    }

    [Fact]
    public async Task A_valid_command_reaches_only_that_machine_in_the_documented_shape()
    {
        var desk = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));

        Assert.Equal(BridgeCommandOutcome.Sent, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.SendText("12-1", "run the tests"), Ct));
        Assert.Equal(BridgeCommandOutcome.Sent, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Answer("12-1", "escape"), Ct));
        Assert.Equal(BridgeCommandOutcome.Sent, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct));

        Assert.Empty(laptop.Frames);
        var text = desk.Frames[0];
        Assert.Equal("bridge_send_text", text.GetProperty("type").GetString());
        Assert.Equal("12-1", text.GetProperty("tabId").GetString());
        Assert.Equal("run the tests", text.GetProperty("text").GetString());
        Assert.True(Guid.TryParse(text.GetProperty("id").GetString(), out _));
        Assert.Equal("escape", desk.Frames[1].GetProperty("choice").GetString());
        Assert.Equal("bridge_clear", desk.Frames[2].GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("bad tab", "text", null)]
    [InlineData("12-1", "", null)]
    [InlineData("12-1", "bell\u0007", null)]
    [InlineData("12-1", "!rm -rf ~", null)]
    [InlineData("12-1", "hello\n!whoami", null)]
    [InlineData("12-1", "hello\n \u2060\uFEFF!whoami", null)]
    [InlineData("12-1", null, "0")]
    [InlineData("12-1", null, "yes")]
    public async Task Invalid_commands_never_leave_the_server(string tabId, string? text, string? choice)
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));
        var command = text is not null ? BridgeCommand.SendText(tabId, text) : BridgeCommand.Answer(tabId, choice!);

        Assert.Equal(BridgeCommandOutcome.Invalid, await _hub.SendBridgeCommandAsync(Ana, "desk", command, Ct));
        Assert.Empty(desk.Frames);
    }

    [Fact]
    public async Task Text_over_the_protocol_limit_is_refused()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));

        var outcome = await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.SendText("12-1", new string('x', BridgeRules.MaxTextLength + 1)), Ct);

        Assert.Equal(BridgeCommandOutcome.Invalid, outcome);
    }

    [Fact]
    public async Task Commands_for_offline_machines_or_machines_without_a_terminal_are_not_sent()
    {
        var desk = await ConnectAsync(Ana, "desk");

        Assert.Equal(BridgeCommandOutcome.NoBridge, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct));
        Assert.Equal(BridgeCommandOutcome.MachineOffline, await _hub.SendBridgeCommandAsync(Ana, "laptop", BridgeCommand.Clear("12-1"), Ct));
        Assert.Empty(desk.Frames);
    }

    [Fact]
    public async Task A_user_can_never_command_another_users_machine()
    {
        var anaDesk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, anaDesk, Tabs(Tab("12-1")));

        var outcome = await _hub.SendBridgeCommandAsync(Bob, "desk", BridgeCommand.SendText("12-1", "hi"), Ct);

        Assert.Equal(BridgeCommandOutcome.MachineOffline, outcome);
        Assert.Empty(anaDesk.Frames);
    }

    [Fact]
    public async Task A_failed_result_is_reported_with_a_known_code_and_unknown_codes_become_internal()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));
        await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct);
        await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Focus("12-1"), Ct);
        var first = desk.Frames[0].GetProperty("id").GetString();
        var second = desk.Frames[1].GetProperty("id").GetString();

        await FrameAsync(Ana, desk, new { type = "bridge_result", id = first, ok = false, error = "busy" });
        await FrameAsync(Ana, desk, new { type = "bridge_result", id = second, ok = false, error = "rm -rf\nforged" });
        await FrameAsync(Ana, desk, new { type = "bridge_result", id = first, ok = false, error = "busy" });

        Assert.Equal(
            [new BridgeCommandFailed("desk", "12-1", BridgeCommandKind.Clear, "busy"), new BridgeCommandFailed("desk", "12-1", BridgeCommandKind.Focus, "internal")],
            _events.Failed.Select(f => f.Failure));
    }

    [Fact]
    public async Task A_result_from_another_socket_than_the_commands_is_ignored()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));
        await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct);
        var id = desk.Frames[0].GetProperty("id").GetString();
        var bobs = await ConnectAsync(Bob, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");

        await FrameAsync(Bob, bobs, new { type = "bridge_result", id, ok = false, error = "busy" });
        await FrameAsync(Ana, laptop, new { type = "bridge_result", id, ok = false, error = "busy" });

        Assert.Empty(_events.Failed);
    }

    [Fact]
    public async Task A_turns_prompt_is_read_checked_and_cleaned()
    {
        var desk = await ConnectAsync(Ana, "desk");

        await FrameAsync(Ana, desk, new
        {
            type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 1, text = "a",
            prompt = "fix\u202E it\u0007\r\nnow", promptTruncated = true, promptSource = "terminal", deliveryId = "bad id!",
        });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 1, text = "b", prompt = "hi", promptSource = "bridge", deliveryId = "d-1" });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 1, text = "c", prompt = new string('a', 4001), promptSource = "terminal" });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 1, text = "d", prompt = "hi", promptSource = "ide" });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 1, text = "e", prompt = "hi" });

        Assert.Equal(
            [
                new BridgeTurnPrompt("fix it\nnow", true, BridgeTurnPrompt.Terminal),
                new BridgeTurnPrompt("hi", false, BridgeTurnPrompt.Bridge, "d-1"),
                null, null, null,
            ],
            _events.Turns.Select(t => t.Turn.Prompt));
    }

    [Fact]
    public async Task Turn_finished_and_needs_you_are_attributed_to_the_sockets_machine_and_validated()
    {
        var desk = await ConnectAsync(Ana, "desk");

        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", machine = "laptop", tabId = "12-1", title = "api", durationMs = 1500, text = "done\nall green" });
        await FrameAsync(Ana, desk, new
        {
            type = "bridge_needs_you", machine = "laptop", tabId = "12-1", title = "api", reason = "Permission: Bash(npm test)",
            options = new object[] { new { choice = "1", label = "Yes" }, new { choice = "x", label = "bad" }, new { choice = "2", label = "No" } },
        });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "../etc", title = "x", durationMs = 1, text = "x" });

        Assert.Equal([(Ana, new BridgeTurnFinished("desk", "12-1", "api", 1500, "done\nall green"))], _events.Turns);
        var (user, needs) = Assert.Single(_events.NeedsYou);
        Assert.Equal(Ana, user);
        Assert.Equal("desk", needs.Machine);
        Assert.Equal([new BridgeOption("1", "Yes"), new BridgeOption("2", "No")], needs.Options);
    }

    [Fact]
    public async Task Send_dropped_is_attributed_to_the_sockets_machine_with_its_delivery_id_and_validated()
    {
        var desk = await ConnectAsync(Ana, "desk");

        await FrameAsync(Ana, desk, new { type = "bridge_send_dropped", machine = "laptop", tabId = "12-1", title = "api", deliveryId = "0190a1b2-0000-7000-8000-000000000001" });
        await FrameAsync(Ana, desk, new { type = "bridge_send_dropped", tabId = "12-1", title = "api", deliveryId = "not valid!" });
        await FrameAsync(Ana, desk, new { type = "bridge_send_dropped", tabId = "../etc", title = "x" });
        await FrameAsync(Ana, desk, new { type = "bridge_something_new", tabId = "12-1" });

        Assert.Equal(
            [(Ana, new BridgeSendDropped("desk", "12-1", "api", "0190a1b2-0000-7000-8000-000000000001")), (Ana, new BridgeSendDropped("desk", "12-1", "api"))],
            _events.Dropped);
    }

    [Fact]
    public async Task Send_text_carries_its_delivery_id_and_tabs_report_delivery_id_support()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, new
        {
            type = "bridge_tabs", bridges = 1,
            tabs = new object[] { new { tabId = "12-1", title = "api", focused = true, remote = true, claude = new { state = "idle" }, deliveryIds = true } },
        });

        await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.SendText("12-1", "hi", "d-1"), Ct);

        Assert.True(Assert.Single(Assert.Single(_hub.GetMachines(Ana)).Tabs).DeliveryIds);
        Assert.Equal("d-1", Assert.Single(desk.Frames).GetProperty("deliveryId").GetString());
    }

    [Fact]
    public async Task Frames_from_a_replaced_socket_are_ignored()
    {
        var old = await ConnectAsync(Ana, "desk");
        await ConnectAsync(Ana, "desk");

        await FrameAsync(Ana, old, Tabs(Tab("12-1")));
        await FrameAsync(Ana, old, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 1, text = "x" });

        Assert.False(Assert.Single(_hub.GetMachines(Ana)).BridgeAvailable);
        Assert.Empty(_events.Turns);
    }

    [Fact]
    public async Task Unanswered_commands_are_forgotten_after_the_timeout()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await FrameAsync(Ana, desk, Tabs(Tab("12-1")));
        await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct);
        var id = desk.Frames[0].GetProperty("id").GetString();

        _clock.Advance(AgentHub.CommandTimeout);
        await _hub.TickAsync(Ct);
        await FrameAsync(Ana, desk, new { type = "bridge_result", id, ok = false, error = "busy" });

        Assert.Empty(_events.Failed);
    }

    public sealed class RecordingEvents : IWorkspaceEvents
    {
        public List<Guid> Changed { get; } = [];
        public List<(Guid UserId, BridgeTurnFinished Turn)> Turns { get; } = [];
        public List<(Guid UserId, BridgeNeedsYou Request)> NeedsYou { get; } = [];
        public List<(Guid UserId, BridgeCommandFailed Failure)> Failed { get; } = [];
        public List<(Guid UserId, BridgeSendDropped Dropped)> Dropped { get; } = [];

        public Task SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct)
        {
            Dropped.Add((userId, dropped));
            return Task.CompletedTask;
        }

        public Task MachinesChangedAsync(Guid userId, CancellationToken ct)
        {
            Changed.Add(userId);
            return Task.CompletedTask;
        }

        public Task TurnFinishedAsync(Guid userId, BridgeTurnFinished turn, CancellationToken ct)
        {
            Turns.Add((userId, turn));
            return Task.CompletedTask;
        }

        public Task NeedsYouAsync(Guid userId, BridgeNeedsYou request, CancellationToken ct)
        {
            NeedsYou.Add((userId, request));
            return Task.CompletedTask;
        }

        public Task CommandFailedAsync(Guid userId, BridgeCommandFailed failure, CancellationToken ct)
        {
            Failed.Add((userId, failure));
            return Task.CompletedTask;
        }
    }
}
