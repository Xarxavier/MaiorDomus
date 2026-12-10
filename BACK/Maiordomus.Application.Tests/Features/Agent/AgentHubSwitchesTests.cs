using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Workspace.SetAsleep;
using Maiordomus.Application.Features.Workspace.SetWorkEnabled;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubMachinesTests;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>The user's switches as the hub applies them: Work on/off for the terminals, and the assistant asleep.</summary>
public class AgentHubSwitchesTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly RecordingEvents _events = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubSwitchesTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddSingleton<IWorkspaceEvents>(_events);
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [new FakeChannel()], _clock, new CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(FakeSocket Socket, bool Accepted)> ConnectAsync(Guid user, string machine)
    {
        var socket = new FakeSocket();
        var accepted = await _hub.ConnectAsync(user, Guid.NewGuid(), machine, socket, Ct);
        return (socket, accepted);
    }

    private async Task<FakeSocket> ConnectWithTerminalAsync(Guid user, string machine)
    {
        var (socket, _) = await ConnectAsync(user, machine);
        await FrameAsync(user, socket, new
        {
            type = "bridge_tabs", bridges = 1,
            tabs = new[] { new { tabId = "12-1", title = "api", focused = true, claude = new { state = "idle" }, remote = true } },
        });
        return socket;
    }

    private Task FrameAsync(Guid user, FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(user, socket, JsonSerializer.Serialize(frame), Ct);

    private async Task StoreWorkAsync(Guid user, bool enabled)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISetWorkEnabledHandler>().ExecuteAsync(Ct, new SetWorkEnabledRequest(user, enabled));
    }

    private async Task StoreAsleepAsync(Guid user, bool asleep)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISetAsleepHandler>().ExecuteAsync(Ct, new SetAsleepRequest(user, asleep));
    }

    private async Task QueueAsync(Guid user, string text)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
    }

    private static IEnumerable<string?> Types(FakeSocket socket) => socket.Frames.Select(f => f.GetProperty("type").GetString());

    [Fact]
    public async Task Every_connect_tells_the_agent_the_stored_work_switch()
    {
        await StoreWorkAsync(Bob, enabled: false);

        var (ana, _) = await ConnectAsync(Ana, "desk");
        var (bob, _) = await ConnectAsync(Bob, "box");

        Assert.Equal([true], ana.WorkStates);
        Assert.Equal([false], bob.WorkStates);
    }

    [Fact]
    public async Task Work_off_tells_every_agent_of_the_user_drops_their_tabs_and_refuses_terminal_commands()
    {
        var desk = await ConnectWithTerminalAsync(Ana, "desk");
        var laptop = await ConnectWithTerminalAsync(Ana, "laptop");
        var bob = await ConnectWithTerminalAsync(Bob, "box");

        await _hub.SetWorkEnabledAsync(Ana, enabled: false, Ct);
        var sent = await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.SendText("12-1", "hi"), Ct);
        var requested = await _hub.RequestAsync(Ana, "desk", BridgeCommand.CloneRepository("https://github.com/acme/rocket"), TimeSpan.FromSeconds(5), Ct);

        Assert.Equal([true, false], desk.WorkStates);
        Assert.Equal([true, false], laptop.WorkStates);
        Assert.Equal([true], bob.WorkStates);
        Assert.Equal(BridgeCommandOutcome.WorkDisabled, sent);
        Assert.Equal(BridgeCommandResult.NotSent(BridgeCommandOutcome.WorkDisabled), requested);
        Assert.Empty(desk.Frames);
        Assert.All(_hub.GetMachines(Ana), m => Assert.False(m.BridgeAvailable));
        Assert.True(Assert.Single(_hub.GetMachines(Bob)).BridgeAvailable);
        Assert.Contains(Ana, _events.Changed);
    }

    [Fact]
    public async Task With_work_off_terminal_events_still_in_flight_are_dropped()
    {
        var desk = await ConnectWithTerminalAsync(Ana, "desk");
        await _hub.SetWorkEnabledAsync(Ana, enabled: false, Ct);

        await FrameAsync(Ana, desk, new { type = "bridge_tabs", bridges = 1, tabs = new[] { new { tabId = "12-1", title = "api", claude = new { state = "idle" } } } });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 10, text = "done" });
        await FrameAsync(Ana, desk, new { type = "bridge_turn_finished", tabId = "12-1", title = "api", durationMs = 10, text = "done", prompt = "typed", promptSource = "terminal" });
        await FrameAsync(Ana, desk, new { type = "bridge_needs_you", tabId = "12-1", title = "api", reason = "Permission" });

        Assert.False(Assert.Single(_hub.GetMachines(Ana)).BridgeAvailable);
        Assert.Empty(_events.Turns);
        Assert.Empty(_events.NeedsYou);
    }

    [Fact]
    public async Task Work_on_again_tells_the_agents_and_their_new_tabs_count()
    {
        var desk = await ConnectWithTerminalAsync(Ana, "desk");
        await _hub.SetWorkEnabledAsync(Ana, enabled: false, Ct);

        await _hub.SetWorkEnabledAsync(Ana, enabled: true, Ct);
        await FrameAsync(Ana, desk, new { type = "bridge_tabs", bridges = 1, tabs = new[] { new { tabId = "12-1", title = "api", claude = new { state = "idle" } } } });

        Assert.Equal([true, false, true], desk.WorkStates);
        Assert.True(Assert.Single(_hub.GetMachines(Ana)).BridgeAvailable);
    }

    [Fact]
    public async Task Sleep_tells_every_agent_of_the_user_and_disconnects_them()
    {
        var (desk, _) = await ConnectAsync(Ana, "desk");
        var (laptop, _) = await ConnectAsync(Ana, "laptop");
        var (bob, _) = await ConnectAsync(Bob, "box");

        await _hub.SleepAsync(Ana, Ct);

        foreach (var socket in new[] { desk, laptop })
        {
            Assert.Equal(["sleep"], Types(socket));
            Assert.Equal(AgentHub.AsleepReason, socket.ClosedWith);
            Assert.Equal(AgentCloseStatus.Normal, socket.ClosedStatus);
            Assert.False(_hub.IsCurrent(socket));
        }

        Assert.False(_hub.GetPresence(Ana).Online);
        Assert.Null(bob.ClosedWith);
        Assert.True(_hub.GetPresence(Bob).Online);
    }

    [Fact]
    public async Task An_agent_connecting_while_asleep_is_sent_to_sleep_and_gets_no_prompt()
    {
        await QueueAsync(Ana, "queued before sleeping");
        await StoreAsleepAsync(Ana, asleep: true);

        var (desk, accepted) = await ConnectAsync(Ana, "desk");

        Assert.False(accepted);
        Assert.Equal(["sleep"], Types(desk));
        Assert.Empty(desk.WorkStates);
        Assert.Equal(AgentHub.AsleepReason, desk.ClosedWith);
        Assert.False(_hub.IsCurrent(desk));
        Assert.False(_hub.GetPresence(Ana).Online);
        Assert.False(await _hub.PromptQueuedAsync(Ana, Ct));
    }

    [Fact]
    public async Task Sleep_cancels_the_prompt_in_flight_and_the_queued_ones_for_good()
    {
        await QueueAsync(Ana, "in flight");
        await QueueAsync(Ana, "still queued");
        await QueueAsync(Bob, "bob's");
        var (desk, _) = await ConnectAsync(Ana, "desk");
        var inFlight = desk.Frames.Single(f => f.GetProperty("type").GetString() == "prompt").GetProperty("id").GetString();

        var cancelled = await _hub.SleepAsync(Ana, Ct);
        // A late answer from the killed run changes nothing.
        await _hub.HandleFrameAsync(Ana, desk, JsonSerializer.Serialize(new { type = "reply", id = inFlight, text = "late", sessionId = "s" }), Ct);
        await StoreAsleepAsync(Ana, asleep: false);
        await _hub.WakeAsync(Ana, Ct);
        var (again, accepted) = await ConnectAsync(Ana, "desk");

        Assert.Equal(2, cancelled);
        var messages = await _db.AllAsync<ConversationMessage>();
        Assert.All(messages.Where(m => m.UserId == Ana), m => Assert.Equal(ConversationMessageStatus.Failed, m.Status));
        Assert.Equal(ConversationMessageStatus.Pending, messages.Single(m => m.UserId == Bob).Status);
        Assert.True(accepted);
        Assert.Empty(again.Frames);
    }

    [Fact]
    public async Task A_connect_that_read_its_switches_before_a_change_gets_the_newer_switches()
    {
        var beforeWorkOff = await _hub.ReadSwitchesAsync(Ana, Ct);
        var beforeSleep = await _hub.ReadSwitchesAsync(Bob, Ct);
        await _hub.SetWorkEnabledAsync(Ana, enabled: false, Ct);
        await _hub.SleepAsync(Bob, Ct);

        var ana = new FakeSocket();
        var anaAccepted = await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", ana, beforeWorkOff, Ct);
        var bob = new FakeSocket();
        var bobAccepted = await _hub.ConnectAsync(Bob, Guid.NewGuid(), "box", bob, beforeSleep, Ct);

        Assert.True(anaAccepted);
        Assert.Equal([false], ana.WorkStates);
        Assert.False(bobAccepted);
        Assert.Equal(["sleep"], Types(bob));
        Assert.False(_hub.IsCurrent(bob));
    }

    [Fact]
    public async Task Work_off_read_on_connect_applies_before_the_connection_is_live()
    {
        await StoreWorkAsync(Ana, enabled: false);

        var desk = await ConnectWithTerminalAsync(Ana, "desk");

        Assert.Equal([false], desk.WorkStates);
        Assert.False(Assert.Single(_hub.GetMachines(Ana)).BridgeAvailable);
        Assert.Equal(BridgeCommandOutcome.WorkDisabled, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct));
    }

    [Fact]
    public async Task Last_reply_goes_out_as_bridge_last_reply_and_its_text_comes_back()
    {
        var desk = await ConnectWithTerminalAsync(Ana, "desk");

        var pending = _hub.RequestAsync(Ana, "desk", BridgeCommand.LastReply("12-1"), TimeSpan.FromSeconds(10), Ct);
        var frame = Assert.Single(desk.Frames);
        await FrameAsync(Ana, desk, new
        {
            type = "bridge_result", id = frame.GetProperty("id").GetString(), ok = true,
            result = new { text = "All tests pass.\u0007\nShip it.", at = "2026-01-15T09:00:00Z" },
        });
        var result = await pending;

        Assert.Equal("bridge_last_reply", frame.GetProperty("type").GetString());
        Assert.Equal("12-1", frame.GetProperty("tabId").GetString());
        Assert.True(result.Ok);
        Assert.Equal("All tests pass.\nShip it.", result.Text);
    }
}
