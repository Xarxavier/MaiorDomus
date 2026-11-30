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

/// <summary>Commands the caller waits for (terminal tools): the frames sent and how their answers come back.</summary>
public class AgentHubRequestTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly RecordingEvents _events = new();
    private readonly AgentHub _hub;

    public AgentHubRequestTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddSingleton<IWorkspaceEvents>(_events);
        _hub = new AgentHub(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), [new FakeChannel()], _clock, new CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<FakeSocket> ConnectAsync(Guid user, string machine, bool terminal = true)
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(user, Guid.NewGuid(), machine, socket, Ct);
        if (terminal)
        {
            await FrameAsync(user, socket, new
            {
                type = "bridge_tabs", bridges = 1,
                tabs = new[] { new { tabId = "12-1", title = "api", cwd = "/srv/dev/api", focused = true, claude = new { state = "idle" }, remote = true } },
            });
        }

        return socket;
    }

    private Task FrameAsync(Guid user, FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(user, socket, JsonSerializer.Serialize(frame), Ct);

    [Fact]
    public async Task Open_tab_goes_out_as_bridge_open_tab_and_its_result_carries_the_new_tab()
    {
        var desk = await ConnectAsync(Ana, "desk");

        var pending = _hub.RequestAsync(Ana, "desk", BridgeCommand.OpenTab("/srv/dev/rocket", "rocket", "/init\nbrief"), Wait, Ct);
        var frame = Assert.Single(desk.Frames);
        Assert.Equal("bridge_open_tab", frame.GetProperty("type").GetString());
        Assert.Equal("/srv/dev/rocket", frame.GetProperty("cwd").GetString());
        Assert.Equal("rocket", frame.GetProperty("title").GetString());
        Assert.True(frame.GetProperty("claude").GetBoolean());
        Assert.Equal("/init\nbrief", frame.GetProperty("prompt").GetString());
        await FrameAsync(Ana, desk, new { type = "bridge_result", id = frame.GetProperty("id").GetString(), ok = true, result = new { tabId = "12-9" } });

        var result = await pending;

        Assert.Equal(new BridgeCommandResult(BridgeCommandOutcome.Sent, true, TabId: "12-9"), result);
        Assert.Equal(0, _hub.PendingCommandCount);
        Assert.Empty(_events.Failed);
    }

    [Fact]
    public async Task Clone_works_without_a_terminal_and_a_taken_folder_comes_back_with_its_path()
    {
        var desk = await ConnectAsync(Ana, "desk", terminal: false);

        var resolve = _hub.RequestAsync(Ana, "desk", BridgeCommand.ResolveClone("https://github.com/acme/rocket"), Wait, Ct);
        var clone = _hub.RequestAsync(Ana, "desk", BridgeCommand.CloneRepository("https://github.com/acme/rocket"), Wait, Ct);
        Assert.Equal(["workspace_resolve", "workspace_clone"], desk.Frames.Select(f => f.GetProperty("type").GetString()));
        Assert.All(desk.Frames, f => Assert.Equal("https://github.com/acme/rocket", f.GetProperty("url").GetString()));
        await FrameAsync(Ana, desk, new { type = "bridge_result", id = desk.Frames[0].GetProperty("id").GetString(), ok = true, result = new { path = "/srv/dev/github/acme/rocket", exists = true } });
        await FrameAsync(Ana, desk, new { type = "bridge_result", id = desk.Frames[1].GetProperty("id").GetString(), ok = false, error = "repo_exists", result = new { path = "/srv/dev/github/acme/rocket" } });

        Assert.Equal(new BridgeCommandResult(BridgeCommandOutcome.Sent, true, Path: "/srv/dev/github/acme/rocket", Exists: true), await resolve);
        Assert.Equal(new BridgeCommandResult(BridgeCommandOutcome.Sent, false, "repo_exists", "/srv/dev/github/acme/rocket"), await clone);
    }

    [Fact]
    public async Task Invalid_commands_offline_machines_and_other_users_machines_get_nothing()
    {
        var desk = await ConnectAsync(Ana, "desk");
        await ConnectAsync(Ana, "server", terminal: false);

        Assert.Equal(BridgeCommandOutcome.Invalid, (await _hub.RequestAsync(Ana, "desk", BridgeCommand.CloneRepository("http://github.com/a/b"), Wait, Ct)).Outcome);
        Assert.Equal(BridgeCommandOutcome.Invalid, (await _hub.RequestAsync(Ana, "desk", BridgeCommand.OpenTab("/srv/x", null, "!whoami"), Wait, Ct)).Outcome);
        Assert.Equal(BridgeCommandOutcome.Invalid, (await _hub.RequestAsync(Ana, "desk", BridgeCommand.OpenTab("/srv/x", new string('t', 65), null), Wait, Ct)).Outcome);
        Assert.Equal(BridgeCommandOutcome.NoBridge, (await _hub.RequestAsync(Ana, "server", BridgeCommand.OpenTab("/srv/x", null, null), Wait, Ct)).Outcome);
        Assert.Equal(BridgeCommandOutcome.MachineOffline, (await _hub.RequestAsync(Bob, "desk", BridgeCommand.OpenTab("/srv/x", null, null), Wait, Ct)).Outcome);
        Assert.Empty(desk.Frames);
    }

    [Fact]
    public async Task No_answer_in_time_is_a_timeout_and_a_lost_connection_is_bridge_unavailable()
    {
        var desk = await ConnectAsync(Ana, "desk");

        var silent = await _hub.RequestAsync(Ana, "desk", BridgeCommand.OpenTab("/srv/x", null, null), TimeSpan.FromMilliseconds(50), Ct);
        var dropped = _hub.RequestAsync(Ana, "desk", BridgeCommand.OpenTab("/srv/x", null, null), Wait, Ct);
        await _hub.DisconnectAsync(Ana, desk);

        Assert.Equal(BridgeCommandResult.Failed("timeout"), silent);
        Assert.Equal(BridgeCommandResult.Failed("bridge_unavailable"), await dropped);
        Assert.Equal(0, _hub.PendingCommandCount);
    }

    [Fact]
    public async Task Only_the_socket_the_request_went_out_on_can_answer_it()
    {
        var desk = await ConnectAsync(Ana, "desk");
        var laptop = await ConnectAsync(Ana, "laptop");
        var pending = _hub.RequestAsync(Ana, "desk", BridgeCommand.OpenTab("/srv/x", null, null), TimeSpan.FromMilliseconds(200), Ct);
        var id = desk.Frames[0].GetProperty("id").GetString();

        await FrameAsync(Ana, laptop, new { type = "bridge_result", id, ok = true, result = new { tabId = "12-9" } });

        Assert.Equal(BridgeCommandResult.Failed("timeout"), await pending);
    }

    [Fact]
    public async Task Tabs_keep_their_working_directory_for_the_users_claude()
    {
        await ConnectAsync(Ana, "desk");

        var tab = Assert.Single(Assert.Single(_hub.GetMachines(Ana)).Tabs);

        Assert.Equal("/srv/dev/api", tab.Cwd);
    }

    [Theory]
    [InlineData("github.com/owner/repo", "github.com/owner/repo")]
    [InlineData("gitlab.example.com/group/sub/repo", "gitlab.example.com/group/sub/repo")]
    [InlineData(null, null)]
    [InlineData("user:token@example.com/owner/repo", null)]
    [InlineData("GitHub.com/Owner/Repo", null)]
    [InlineData("github.com", null)]
    [InlineData("https://github.com/owner/repo", null)]
    public async Task Tabs_keep_only_a_normalized_project_key(string? reported, string? kept)
    {
        var socket = await ConnectAsync(Ana, "desk", terminal: false);
        await FrameAsync(Ana, socket, new
        {
            type = "bridge_tabs", bridges = 1,
            tabs = new[] { new { tabId = "12-1", title = "api", cwd = "/srv/dev/api", project = reported, focused = true, claude = new { state = "idle" }, remote = true } },
        });

        Assert.Equal(kept, Assert.Single(Assert.Single(_hub.GetMachines(Ana)).Tabs).Project);
    }

    [Fact]
    public async Task A_project_longer_than_the_limit_is_dropped()
    {
        var socket = await ConnectAsync(Ana, "desk", terminal: false);
        var project = "github.com/" + new string('a', BridgeRules.MaxProjectLength);
        await FrameAsync(Ana, socket, new
        {
            type = "bridge_tabs", bridges = 1,
            tabs = new[] { new { tabId = "12-1", title = "api", project, focused = true, claude = new { state = "idle" }, remote = true } },
        });

        Assert.Null(Assert.Single(Assert.Single(_hub.GetMachines(Ana)).Tabs).Project);
    }
}
