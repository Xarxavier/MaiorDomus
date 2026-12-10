using System.Globalization;
using Maiordomus.Agent.Infrastructure.Bridge;
using Maiordomus.Agent.Protocol;
using Maiordomus.Agent.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Infrastructure.Bridge;

/// <summary>
/// <c>bridge_update_target</c> and <c>install_update</c> through the fake bridge: the answers, the feature flag, and following each
/// terminal instance through its restart. Timers run on a fake clock and notices are sent synchronously, so every absence is
/// checked right after advancing the clock or finishing a scan, never after a sleep.
/// </summary>
public sealed class BridgeManagerUpdateTests : IAsyncDisposable
{
    private const int AlivePid = 4242;
    private static readonly string[] UpdateFeatures = ["delivery_id", "send_dropped", "install_update"];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "maiordomus-bridge-update-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAgentConnection _server = new();
    private readonly List<FakeBridgeServer> _bridges = [];
    private readonly HashSet<int> _alive = [.. Enumerable.Range(AlivePid, 10)];
    private readonly FakeTimeProvider _time = new();
    private readonly BridgeManager _manager;

    public BridgeManagerUpdateTests()
    {
        _manager = new BridgeManager(_dir, "desk", pid => _alive.Contains(pid), time: _time, updateTimeout: TimeSpan.FromMilliseconds(300));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Instance(int pid) => pid.ToString(CultureInfo.InvariantCulture);

    private static BridgeCommandFrame Update(int pid = AlivePid, string id = "c-1") =>
        new(id, BridgeCommandKind.InstallUpdate, string.Empty, null, null, Instance: Instance(pid));

    private static object Installing(string? from = "1.0.0", string? to = "1.1.0", string? restart = "auto") =>
        new { ok = true, result = new { status = "installing", from, to, restart } };

    private FakeBridgeServer Bridge(string version = "1.0.0", string[]? features = null, bool focused = false)
    {
        var tab = new
        {
            tabId = "t-" + Guid.NewGuid().ToString("N")[..8], title = "api", focused,
            claude = new { state = "idle" }, remote = true,
        };
        var bridge = new FakeBridgeServer("token-" + Guid.NewGuid().ToString("N"), tab) { Version = version, Features = features ?? UpdateFeatures };
        _bridges.Add(bridge);
        return bridge;
    }

    /// <summary>A connected terminal on <paramref name="pid"/>; returns it with its discovery file.</summary>
    private async Task<(FakeBridgeServer Bridge, string File)> ConnectedAsync(
        object? answer = null, string[]? features = null, int pid = AlivePid, string version = "1.0.0", bool focused = false)
    {
        var bridge = Bridge(version, features, focused);
        if (answer is not null)
        {
            bridge.InstallUpdateResponse = answer;
        }

        var file = bridge.WriteDiscoveryFile(_dir, pid);
        await _manager.AttachAsync(_server, Ct);
        await _manager.ScanAsync(Ct);
        return (bridge, file);
    }

    /// <summary>The terminal closes its connection (it swaps its executable); returns once the agent saw it go.</summary>
    private async Task DropAsync(FakeBridgeServer old, string file)
    {
        var before = _manager.ConnectedBridges;
        old.DropClients();
        File.Delete(file);
        await WaitUntilAsync(() => _manager.ConnectedBridges == before - 1, "the old connection dropped");
    }

    /// <summary>The terminal comes back as a new process on a new port reporting <paramref name="version"/>.</summary>
    private async Task ReturnAsync(string version, int pid)
    {
        var before = _manager.ConnectedBridges;
        Bridge(version).WriteDiscoveryFile(_dir, pid);
        await _manager.ScanAsync(Ct);
        Assert.Equal(before + 1, _manager.ConnectedBridges);
    }

    private BridgeResultFrame Result(string id = "c-1")
    {
        lock (_server.Sent)
        {
            return Assert.Single(_server.Sent.OfType<BridgeResultFrame>(), r => r.Id == id);
        }
    }

    private List<BridgeTerminalUpdateFrame> Notices()
    {
        lock (_server.Sent)
        {
            return [.. _server.Sent.OfType<BridgeTerminalUpdateFrame>()];
        }
    }

    private static BridgeTerminalUpdateFrame Notice(string status, string? version = null, int pid = AlivePid) =>
        new("desk", Instance(pid), status, version);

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
    public async Task The_update_target_names_the_focused_terminal_and_changes_nothing()
    {
        var (other, _) = await ConnectedAsync(pid: AlivePid + 1, version: "2.0.0");
        var (focused, _) = await ConnectedAsync(pid: AlivePid, focused: true);

        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.UpdateTarget, string.Empty, null, null), _server, Ct);

        Assert.Equal(new BridgeResultFrame("c-1", true, null, Target: new TerminalUpdateTarget(Instance(AlivePid), "fake-terminal", "1.0.0", Focused: true)), Result());
        Assert.All(focused.Requests.Concat(other.Requests), r => Assert.Equal("list", r.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task Without_a_focused_tab_the_most_recent_terminal_is_the_target_and_one_without_the_feature_is_unsupported()
    {
        await ConnectedAsync(pid: AlivePid);
        await ConnectedAsync(pid: AlivePid + 1, features: ["delivery_id"]);

        await _manager.HandleAsync(new BridgeCommandFrame("c-1", BridgeCommandKind.UpdateTarget, string.Empty, null, null), _server, Ct);

        Assert.Equal(new BridgeResultFrame("c-1", false, "update_unsupported"), Result());
    }

    [Fact]
    public async Task Installing_is_asked_without_params_and_its_versions_and_restart_come_back()
    {
        var (bridge, _) = await ConnectedAsync();

        await _manager.HandleAsync(Update(), _server, Ct);

        var request = Assert.Single(bridge.Requests, r => r.GetProperty("type").GetString() == "install_update");
        Assert.Equal(["id", "type"], request.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new BridgeResultFrame("c-1", true, null, Update: new TerminalUpdateResult("installing", "1.0.0", "1.1.0", null, "auto")), Result());
        Assert.Equal(1, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task A_confirmed_instance_that_is_gone_is_target_changed_and_a_malformed_one_invalid()
    {
        var (bridge, _) = await ConnectedAsync();

        await _manager.HandleAsync(Update(pid: AlivePid + 7, id: "c-1"), _server, Ct);
        await _manager.HandleAsync(new BridgeCommandFrame("c-2", BridgeCommandKind.InstallUpdate, string.Empty, null, null, Instance: "../1"), _server, Ct);

        Assert.Equal(new BridgeResultFrame("c-1", false, "target_changed"), Result("c-1"));
        Assert.Equal(new BridgeResultFrame("c-2", false, "invalid"), Result("c-2"));
        Assert.DoesNotContain(bridge.Requests, r => r.GetProperty("type").GetString() == "install_update");
    }

    [Fact]
    public async Task Up_to_date_and_in_progress_are_forwarded_and_follow_nothing()
    {
        var (bridge, _) = await ConnectedAsync(new { ok = true, result = new { status = "up_to_date", version = "1.0.0" } });

        await _manager.HandleAsync(Update(id: "c-1"), _server, Ct);
        bridge.InstallUpdateResponse = new { ok = true, result = new { status = "in_progress", to = "1.1.0" } };
        await _manager.HandleAsync(Update(id: "c-2"), _server, Ct);

        Assert.Equal(new TerminalUpdateResult("up_to_date", Version: "1.0.0"), Result("c-1").Update);
        Assert.Equal(new TerminalUpdateResult("in_progress", To: "1.1.0"), Result("c-2").Update);
        Assert.Equal(0, _manager.FollowedUpdates);
    }

    [Theory]
    [InlineData("update_check_failed", "update_check_failed")]
    [InlineData("install_unavailable", "install_unavailable")]
    [InlineData("internal", "internal")]
    [InlineData("disk full while writing the installer", "internal")]
    public async Task Terminal_errors_are_reduced_to_known_codes(string error, string expected)
    {
        await ConnectedAsync(new { ok = false, error });

        await _manager.HandleAsync(Update(), _server, Ct);

        Assert.Equal(new BridgeResultFrame("c-1", false, expected), Result());
        Assert.Equal(0, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task A_terminal_without_the_feature_is_never_asked_and_answers_update_unsupported()
    {
        var (bridge, _) = await ConnectedAsync(features: ["delivery_id"]);

        await _manager.HandleAsync(Update(), _server, Ct);

        Assert.Equal(new BridgeResultFrame("c-1", false, "update_unsupported"), Result());
        Assert.DoesNotContain(bridge.Requests, r => r.GetProperty("type").GetString() == "install_update");
    }

    [Theory]
    [InlineData("1.2.3\nfake line")]
    [InlineData("v1.2.3")]
    [InlineData("1.2.3-" + "abcdefghijklmnopqrstuvwxyz")]
    [InlineData("<b>1</b>")]
    [InlineData("1")]
    [InlineData("")]
    public async Task Malformed_or_oversized_versions_are_dropped(string bad)
    {
        await ConnectedAsync(Installing(bad, bad));

        await _manager.HandleAsync(Update(), _server, Ct);

        Assert.Equal(new TerminalUpdateResult("installing", null, null, null, "auto"), Result().Update);
    }

    [Fact]
    public async Task An_unknown_status_is_internal()
    {
        await ConnectedAsync(new { ok = true, result = new { status = "rebooting the planet" } });

        await _manager.HandleAsync(Update(), _server, Ct);

        Assert.Equal(new BridgeResultFrame("c-1", false, "internal"), Result());
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("soon")]
    [InlineData(null)]
    public async Task Anything_but_an_explicit_auto_restart_is_confirm(string? restart)
    {
        await ConnectedAsync(Installing(restart: restart));

        await _manager.HandleAsync(Update(), _server, Ct);

        Assert.Equal("confirm", Result().Update!.Restart);
    }

    [Fact]
    public async Task The_expected_drop_is_no_error_and_a_return_on_the_announced_version_is_reported_once()
    {
        var (bridge, file) = await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);

        await DropAsync(bridge, file);
        await ReturnAsync("1.1.0", AlivePid + 1);
        _time.Advance(TerminalUpdateWatches.ConfirmTimeToLive);

        Assert.Equal([Notice(BridgeTerminalUpdateFrame.Updated, "1.1.0")], Notices());
        Assert.Equal(0, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task A_return_on_a_version_other_than_the_announced_one_is_not_an_update()
    {
        var (bridge, file) = await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);

        await DropAsync(bridge, file);
        await ReturnAsync("1.0.5", AlivePid + 1);

        Assert.Empty(Notices());
        Assert.Equal(1, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task A_return_on_the_same_version_is_reported_once_as_still_on_it_and_ends_the_watch()
    {
        var (bridge, file) = await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);

        await DropAsync(bridge, file);
        await ReturnAsync("1.0.0", AlivePid + 1);
        _time.Advance(TerminalUpdateWatches.ConfirmTimeToLive);

        Assert.Equal([Notice(BridgeTerminalUpdateFrame.SameVersion, "1.0.0")], Notices());
        Assert.Equal(0, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task Another_window_on_the_old_version_before_the_drop_is_not_a_return()
    {
        await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);

        await ReturnAsync("1.0.0", AlivePid + 1);

        Assert.Empty(Notices());
        Assert.Equal(1, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task Without_any_valid_version_an_update_is_never_announced()
    {
        var (bridge, file) = await ConnectedAsync(Installing("garbage", "garbage"), version: "not a version");
        await _manager.HandleAsync(Update(), _server, Ct);

        await DropAsync(bridge, file);
        await ReturnAsync("1.1.0", AlivePid + 1);

        Assert.Empty(Notices());
    }

    [Fact]
    public async Task An_auto_restart_that_never_drops_is_reported_once_after_the_window_and_dropped_after_its_time_to_live()
    {
        await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);

        _time.Advance(TerminalUpdateWatches.RestartWindow - TimeSpan.FromSeconds(1));
        var early = Notices();
        _time.Advance(TimeSpan.FromSeconds(1));
        var warned = Notices();
        _time.Advance(TerminalUpdateWatches.AutoTimeToLive);

        Assert.Empty(early);
        Assert.Equal([Notice(BridgeTerminalUpdateFrame.NotRestarted)], warned);
        Assert.Equal(warned, Notices());
        Assert.Equal(0, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task A_confirm_restart_raises_no_warning_and_a_later_return_on_the_new_version_is_reported()
    {
        var (bridge, file) = await ConnectedAsync(Installing(restart: "confirm"));
        await _manager.HandleAsync(Update(), _server, Ct);

        _time.Advance(TimeSpan.FromHours(1));
        var beforeRestart = Notices();
        await DropAsync(bridge, file);
        await ReturnAsync("1.1.0", AlivePid + 1);

        Assert.Empty(beforeRestart);
        Assert.Equal([Notice(BridgeTerminalUpdateFrame.Updated, "1.1.0")], Notices());
    }

    [Fact]
    public async Task A_confirm_watch_is_dropped_silently_after_its_time_to_live()
    {
        await ConnectedAsync(Installing(restart: "confirm"));
        await _manager.HandleAsync(Update(), _server, Ct);

        _time.Advance(TerminalUpdateWatches.ConfirmTimeToLive);

        Assert.Equal(0, _manager.FollowedUpdates);
        Assert.Empty(Notices());
    }

    [Fact]
    public async Task A_drop_with_no_return_is_reported_once_and_a_later_return_still_counts()
    {
        var (bridge, file) = await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);
        await DropAsync(bridge, file);

        _time.Advance(TerminalUpdateWatches.ReturnWindow - TimeSpan.FromSeconds(1));
        var early = Notices();
        _time.Advance(TerminalUpdateWatches.ReturnWindow);
        await ReturnAsync("1.1.0", AlivePid + 1);

        Assert.Empty(early);
        Assert.Equal([Notice(BridgeTerminalUpdateFrame.NotReturned), Notice(BridgeTerminalUpdateFrame.Updated, "1.1.0")], Notices());
    }

    [Fact]
    public async Task An_install_that_times_out_is_followed_and_a_return_on_a_newer_version_is_reported()
    {
        var (bridge, file) = await ConnectedAsync();
        bridge.Silent = true;

        await _manager.HandleAsync(Update(), _server, Ct);
        await DropAsync(bridge, file);
        await ReturnAsync("1.1.0", AlivePid + 1);

        Assert.Equal(new BridgeResultFrame("c-1", false, "timeout"), Result());
        Assert.Equal([Notice(BridgeTerminalUpdateFrame.Updated, "1.1.0")], Notices());
    }

    [Fact]
    public async Task A_drop_before_the_answer_is_followed_and_a_return_on_a_newer_version_is_reported()
    {
        var (bridge, file) = await ConnectedAsync();
        bridge.DropOnInstallUpdate = true;

        await _manager.HandleAsync(Update(), _server, Ct);
        File.Delete(file);
        await WaitUntilAsync(() => _manager.ConnectedBridges == 0, "the connection dropped");
        await ReturnAsync("1.1.0", AlivePid + 1);

        Assert.Equal(new BridgeResultFrame("c-1", false, "bridge_unavailable"), Result());
        Assert.Equal([Notice(BridgeTerminalUpdateFrame.Updated, "1.1.0")], Notices());
    }

    [Fact]
    public async Task Overlapping_updates_of_two_terminals_are_followed_separately()
    {
        var (first, firstFile) = await ConnectedAsync(pid: AlivePid);
        await ConnectedAsync(Installing(restart: "confirm"), pid: AlivePid + 1);

        await _manager.HandleAsync(Update(AlivePid, "c-1"), _server, Ct);
        await _manager.HandleAsync(Update(AlivePid + 1, "c-2"), _server, Ct);
        var both = _manager.FollowedUpdates;
        await DropAsync(first, firstFile);
        await ReturnAsync("1.1.0", AlivePid + 2);

        Assert.Equal(2, both);
        Assert.Equal([Notice(BridgeTerminalUpdateFrame.Updated, "1.1.0", AlivePid)], Notices());
        Assert.Equal(1, _manager.FollowedUpdates);
    }

    [Fact]
    public async Task Work_off_forgets_every_update()
    {
        await ConnectedAsync();
        await _manager.HandleAsync(Update(), _server, Ct);

        await _manager.StopAsync();
        _time.Advance(TerminalUpdateWatches.RestartWindow * 2);

        Assert.Equal(0, _manager.FollowedUpdates);
        Assert.Empty(Notices());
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
