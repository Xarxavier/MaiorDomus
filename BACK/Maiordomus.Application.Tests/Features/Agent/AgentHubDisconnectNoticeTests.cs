using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>
/// When the agent working on a prompt drops and none of the user's agents is back within the grace period, the chat's
/// indicator stops and the user is told once; the prompt (and its indicator) start again when an agent connects. Nothing
/// is said for a blip, a revoked token, a sleeping assistant or a stopping server.
/// </summary>
public class AgentHubDisconnectNoticeTests
{
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _clock = new(TestClock.DefaultStart);
    private readonly FakeChannel _channel = new();
    private readonly FakeLifetime _lifetime = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubDisconnectNoticeTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, new CapturingLogger(), _lifetime);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> QueueAsync(string text = "hi")
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(Ana, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result.MessageId;
    }

    private async Task<FakeSocket> ConnectAsync(string? machine = null, Guid? token = null)
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, token ?? Guid.NewGuid(), machine, socket, Ct);
        return socket;
    }

    /// <summary>Lets the grace period run out and waits for whatever the hub then does in the background.</summary>
    private async Task GraceOverAsync()
    {
        _clock.Advance(AgentHub.DisconnectNoticeGrace);
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Nothing_is_said_during_the_grace_period()
    {
        await QueueAsync();
        var socket = await ConnectAsync();
        _channel.Calls.Clear();

        await _hub.DisconnectAsync(Ana, socket);
        _clock.Advance(AgentHub.DisconnectNoticeGrace - TimeSpan.FromMilliseconds(1));

        // The notice waits on the hub's clock: until the grace is over it cannot have run.
        Assert.False(_hub.WhenIdleAsync().IsCompleted);
        Assert.Empty(_channel.Calls);
        await GraceOverAsync();
        Assert.Equal(["stop:100", "send:100"], _channel.Calls);
    }

    [Fact]
    public async Task After_the_grace_the_indicator_stops_and_the_user_is_told_once()
    {
        await QueueAsync();
        var socket = await ConnectAsync();
        _channel.Calls.Clear();

        await _hub.DisconnectAsync(Ana, socket);
        await GraceOverAsync();

        Assert.Equal(["stop:100", "send:100"], _channel.Calls);
        Assert.Equal([("100", AgentHub.DisconnectedText)], _channel.Sent);
    }

    [Fact]
    public async Task A_blip_within_the_grace_says_nothing_and_keeps_the_indicator()
    {
        var prompt = await QueueAsync();
        var first = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, first);
        _clock.Advance(TimeSpan.FromSeconds(5));

        var second = await ConnectAsync();
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
        Assert.DoesNotContain("stop:100", _channel.Calls);
        Assert.Equal(2, _channel.Working.Count(w => w.PromptId == prompt));
        Assert.Equal(prompt.ToString(), Assert.Single(second.Frames).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_notice_dropped_by_a_blip_still_comes_for_a_later_drop()
    {
        await QueueAsync();
        var first = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, first);
        var second = await ConnectAsync();
        // The dropped notice finished (and its cancellation source was disposed).
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        await _hub.DisconnectAsync(Ana, second);
        await GraceOverAsync();
        var third = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, third);
        await GraceOverAsync();

        Assert.Equal([("100", AgentHub.DisconnectedText)], _channel.Sent);
    }

    [Fact]
    public async Task A_stuck_indicator_stop_never_holds_the_queue_lock_beyond_its_bound()
    {
        await QueueAsync();
        var socket = await ConnectAsync();
        var stuck = new TaskCompletionSource();
        _channel.StopGate = stuck;

        await _hub.DisconnectAsync(Ana, socket);
        _clock.Advance(AgentHub.DisconnectNoticeGrace);
        for (var i = 0; i < 100 && !_channel.Calls.Contains("stop:100"); i++)
        {
            await Task.Delay(20, Ct);
        }

        // Let the bounded wait start its timer before the clock moves.
        await Task.Delay(50, Ct);
        _clock.Advance(AgentHub.StopWorkingBound);
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal([("100", AgentHub.DisconnectedText)], _channel.Sent);
        // The queue lock is free again: a reconnect sends the prompt.
        var again = await ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Single(again.Frames);
        stuck.SetResult();
    }

    [Fact]
    public async Task On_reconnect_after_the_notice_the_prompt_is_sent_again_and_its_indicator_restarts()
    {
        var prompt = await QueueAsync();
        var first = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, first);
        await GraceOverAsync();

        var second = await ConnectAsync();

        Assert.Equal(prompt.ToString(), Assert.Single(second.Frames).GetProperty("id").GetString());
        Assert.Equal(2, _channel.Working.Count(w => w.PromptId == prompt));
        Assert.Equal("work:100", _channel.Calls[^1]);
    }

    [Fact]
    public async Task A_flapping_agent_tells_the_user_only_once_per_prompt()
    {
        await QueueAsync();
        var first = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, first);
        await GraceOverAsync();
        var second = await ConnectAsync();

        await _hub.DisconnectAsync(Ana, second);
        await GraceOverAsync();

        Assert.Equal([("100", AgentHub.DisconnectedText)], _channel.Sent);
    }

    [Fact]
    public async Task Another_live_agent_takes_the_prompt_and_nothing_is_said()
    {
        var prompt = await QueueAsync();
        var desk = await ConnectAsync("desk");
        var laptop = await ConnectAsync("laptop");

        await _hub.DisconnectAsync(Ana, desk);
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
        Assert.Equal(prompt.ToString(), Assert.Single(laptop.Frames).GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_idle_agent_dropping_says_nothing()
    {
        var socket = await ConnectAsync();

        await _hub.DisconnectAsync(Ana, socket);
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
        Assert.DoesNotContain("stop:100", _channel.Calls);
    }

    [Fact]
    public async Task An_answered_prompt_is_not_announced_when_its_agent_drops_afterwards()
    {
        var prompt = await QueueAsync();
        var socket = await ConnectAsync();
        await _hub.HandleFrameAsync(Ana, socket, $$"""{"type":"reply","id":"{{prompt}}","text":"done","sessionId":"s"}""", Ct);

        await _hub.DisconnectAsync(Ana, socket);
        await GraceOverAsync();

        Assert.Equal([("100", "done")], _channel.Sent);
    }

    [Fact]
    public async Task Putting_the_assistant_to_sleep_during_the_grace_says_nothing()
    {
        await QueueAsync();
        var socket = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, socket);

        await _hub.SleepAsync(Ana, Ct);
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
    }

    [Fact]
    public async Task Agents_sent_to_sleep_say_nothing()
    {
        await QueueAsync();
        await ConnectAsync();

        await _hub.SleepAsync(Ana, Ct);
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
    }

    [Fact]
    public async Task A_revoked_token_says_nothing()
    {
        await QueueAsync();
        var token = Guid.NewGuid();
        await ConnectAsync(token: token);

        await _hub.DisconnectTokenAsync(token, Ct);
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
    }

    [Fact]
    public async Task A_stopping_server_says_nothing()
    {
        await QueueAsync();
        var first = await ConnectAsync("desk");
        var second = await ConnectAsync("laptop");
        await _hub.DisconnectAsync(Ana, first);

        // The server stops: agents drop as it shuts down, and a notice already waiting is dropped too.
        _lifetime.Stop();
        await _hub.DisconnectAsync(Ana, second);
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
    }

    [Fact]
    public async Task A_notice_waiting_when_the_server_stops_is_dropped()
    {
        await QueueAsync();
        var socket = await ConnectAsync();
        await _hub.DisconnectAsync(Ana, socket);

        _lifetime.Stop();
        await GraceOverAsync();

        Assert.Empty(_channel.Sent);
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void Stop() => _stopping.Cancel();

        public void StopApplication() => Stop();
    }
}
