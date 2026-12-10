using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubMachinesTests;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>The terminal update through the relay: the frames sent, the checked answers, and the agent's later news.</summary>
public class AgentHubTerminalUpdateTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly RecordingNotices _notices = new();
    private readonly AgentHub _hub;

    public AgentHubTerminalUpdateTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddSingleton<IWorkspaceEvents>(new RecordingEvents());
        services.AddSingleton<ITerminalUpdateNotices>(_notices);
        _hub = new AgentHub(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), [new FakeChannel()], _clock, new CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<FakeSocket> ConnectAsync()
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", socket, Ct);
        await _hub.SetWorkEnabledAsync(Ana, true, Ct);
        await FrameAsync(socket, new
        {
            type = "bridge_tabs", bridges = 1,
            tabs = new[] { new { tabId = "12-1", title = "api", focused = true, claude = new { state = "idle" }, remote = true } },
        });
        socket.Frames.Clear();
        return socket;
    }

    private Task FrameAsync(FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(Ana, socket, JsonSerializer.Serialize(frame), Ct);

    private async Task<(JsonElement Sent, BridgeCommandResult Result)> RequestAsync(BridgeCommand command, object result)
    {
        var desk = await ConnectAsync();
        var pending = _hub.RequestAsync(Ana, "desk", command, Wait, Ct);
        var frame = Assert.Single(desk.Frames);
        await FrameAsync(desk, new { type = "bridge_result", id = frame.GetProperty("id").GetString(), ok = true, result });
        return (frame, await pending);
    }

    private static string[] Names(JsonElement frame) => [.. frame.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task Install_update_goes_out_with_only_the_confirmed_instance_and_its_answer_comes_back_checked()
    {
        var (sent, result) = await RequestAsync(BridgeCommand.InstallUpdate("4242"), new { status = "installing", from = "1.11.1", to = "1.12.0", restart = "auto" });

        Assert.Equal(["id", "instance", "type"], Names(sent));
        Assert.Equal("bridge_install_update", sent.GetProperty("type").GetString());
        Assert.Equal("4242", sent.GetProperty("instance").GetString());
        Assert.Equal(new BridgeUpdate(BridgeUpdate.Installing, "1.11.1", "1.12.0", null, AutoRestart: true), result.Update);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12a")]
    [InlineData("0")]
    [InlineData("12345678901")]
    public async Task An_install_update_without_a_valid_instance_is_never_sent(string instance)
    {
        var desk = await ConnectAsync();

        var result = await _hub.RequestAsync(Ana, "desk", BridgeCommand.InstallUpdate(instance), Wait, Ct);

        Assert.Equal(BridgeCommandOutcome.Invalid, result.Outcome);
        Assert.Empty(desk.Frames);
    }

    [Fact]
    public async Task The_update_target_is_asked_without_params_and_comes_back_checked()
    {
        var (sent, result) = await RequestAsync(BridgeCommand.UpdateTarget(), new { instance = "4242", app = "term", version = "1.11.1", focused = true });

        Assert.Equal(["id", "type"], Names(sent));
        Assert.Equal("bridge_update_target", sent.GetProperty("type").GetString());
        Assert.Equal(new BridgeUpdateTarget("4242", "term", "1.11.1", true), result.Target);
    }

    [Fact]
    public async Task Only_an_agent_announcing_terminal_update_is_reported_able_to_update_the_terminal()
    {
        var old = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "old", [AgentProtocol.CancelCapability, AgentProtocol.ContextCapability], old, await _hub.ReadSwitchesAsync(Ana, Ct), Ct);
        var byHeader = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "header", [AgentProtocol.TerminalUpdateCapability], byHeader, await _hub.ReadSwitchesAsync(Ana, Ct), Ct);
        var byHello = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "hello", [], byHello, await _hub.ReadSwitchesAsync(Ana, Ct), Ct);
        await FrameAsync(byHello, new { type = "hello", agentVersion = "0.7.0", claudeVersion = "2.1", capabilities = new[] { "context", "terminal_update" } });

        var machines = _hub.GetMachines(Ana).ToDictionary(m => m.Name, m => m.CanUpdateTerminal);

        Assert.Equal(new Dictionary<string, bool> { ["header"] = true, ["hello"] = true, ["old"] = false }, machines);
    }

    [Theory]
    [InlineData("evil\napp", "1.11.1", "terminal", "1.11.1")]
    [InlineData("  padded", "1.11.1", "terminal", "1.11.1")]
    [InlineData("a-very-long-terminal-application-name-over-forty", "x", "terminal", null)]
    public async Task An_odd_app_name_is_shown_generically_and_a_bad_version_not_at_all(string app, string version, string shownApp, string? shownVersion)
    {
        var (_, result) = await RequestAsync(BridgeCommand.UpdateTarget(), new { instance = "4242", app, version, focused = false });

        Assert.Equal(new BridgeUpdateTarget("4242", shownApp, shownVersion, false), result.Target);
    }

    [Fact]
    public async Task A_target_without_a_valid_instance_is_no_target()
    {
        var (_, result) = await RequestAsync(BridgeCommand.UpdateTarget(), new { instance = "../4242", app = "term" });

        Assert.Null(result.Target);
    }

    [Theory]
    [InlineData("1.12.0\n✅ fake")]
    [InlineData("1.12.0-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("<script>")]
    [InlineData("12")]
    public async Task Malformed_or_oversized_versions_are_dropped(string bad)
    {
        var (_, result) = await RequestAsync(BridgeCommand.InstallUpdate("4242"), new { status = "up_to_date", version = bad, from = bad, to = bad });

        Assert.Equal(new BridgeUpdate(BridgeUpdate.UpToDate), result.Update);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("whenever")]
    [InlineData(null)]
    public async Task Only_an_explicit_auto_restart_counts_as_one(string? restart)
    {
        var (_, result) = await RequestAsync(BridgeCommand.InstallUpdate("4242"), new { status = "installing", from = "1.11.1", to = "1.12.0", restart });

        Assert.False(result.Update!.AutoRestart);
    }

    [Fact]
    public async Task An_unknown_status_carries_no_update()
    {
        var (_, result) = await RequestAsync(BridgeCommand.InstallUpdate("4242"), new { status = "exploding" });

        Assert.Null(result.Update);
    }

    [Theory]
    [InlineData("update_check_failed")]
    [InlineData("install_unavailable")]
    [InlineData("update_unsupported")]
    [InlineData("target_changed")]
    [InlineData("internal")]
    public async Task Update_errors_are_known_codes(string error)
    {
        var desk = await ConnectAsync();
        var pending = _hub.RequestAsync(Ana, "desk", BridgeCommand.InstallUpdate("4242"), Wait, Ct);
        var id = Assert.Single(desk.Frames).GetProperty("id").GetString();
        await FrameAsync(desk, new { type = "bridge_result", id, ok = false, error });

        Assert.Equal(BridgeCommandResult.Failed(error), await pending);
    }

    [Fact]
    public async Task Update_news_is_handed_on_with_the_sockets_machine_and_a_checked_version()
    {
        var desk = await ConnectAsync();

        await FrameAsync(desk, new { type = "bridge_terminal_update", machine = "spoofed", instance = "4242", status = "updated", version = "1.12.0" });
        await FrameAsync(desk, new { type = "bridge_terminal_update", instance = "4242", status = "same_version", version = "1.12.0\nclick here" });
        await FrameAsync(desk, new { type = "bridge_terminal_update", instance = "4242", status = "not_returned" });

        Assert.Equal(
            [
                (Ana, new BridgeTerminalUpdated("desk", "4242", BridgeTerminalUpdated.Updated, "1.12.0")),
                (Ana, new BridgeTerminalUpdated("desk", "4242", BridgeTerminalUpdated.SameVersion, null)),
                (Ana, new BridgeTerminalUpdated("desk", "4242", BridgeTerminalUpdated.NotReturned, null)),
            ],
            _notices.Received);
    }

    [Theory]
    [InlineData("""{"type":"bridge_terminal_update","status":"updated","version":"1.12.0"}""")]
    [InlineData("""{"type":"bridge_terminal_update","instance":"pid-1","status":"updated","version":"1.12.0"}""")]
    [InlineData("""{"type":"bridge_terminal_update","instance":4242,"status":"updated"}""")]
    [InlineData("""{"type":"bridge_terminal_update","instance":"4242","status":"something else"}""")]
    [InlineData("""{"type":"bridge_terminal_update","instance":"4242"}""")]
    [InlineData("""{"type":"bridge_terminal_update","instance":"4242","status":["updated"]}""")]
    public async Task Malformed_update_news_is_dropped(string json)
    {
        var desk = await ConnectAsync();

        await _hub.HandleFrameAsync(Ana, desk, json, Ct);

        Assert.Empty(_notices.Received);
    }

    [Fact]
    public async Task Update_news_is_dropped_while_work_is_off()
    {
        var desk = await ConnectAsync();
        await _hub.SetWorkEnabledAsync(Ana, false, Ct);

        await FrameAsync(desk, new { type = "bridge_terminal_update", instance = "4242", status = "updated", version = "1.12.0" });

        Assert.Empty(_notices.Received);
    }

    private sealed class RecordingNotices : ITerminalUpdateNotices
    {
        public List<(Guid UserId, BridgeTerminalUpdated Update)> Received { get; } = [];

        public Task TerminalUpdatedAsync(Guid userId, BridgeTerminalUpdated update, CancellationToken ct)
        {
            Received.Add((userId, update));
            return Task.CompletedTask;
        }
    }
}
