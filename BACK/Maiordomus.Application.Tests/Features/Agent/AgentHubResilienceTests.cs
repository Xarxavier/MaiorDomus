using System.Text.Json;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>
/// One user's failing queue never stops another user's heartbeat, connect or pump; a session missing on its machine sends
/// the prompt out again fresh, with context, without bothering the user.
/// </summary>
public class AgentHubResilienceTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly string[] ContextAgent = [AgentProtocol.CancelCapability, AgentProtocol.ProgressCapability, AgentProtocol.ContextCapability];

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly AgentHubTests.FakeChannel _channel = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;
    private readonly HashSet<Guid> _broken = [];

    public AgentHubResilienceTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddSingleton(_broken);
        services.AddScoped<GetNextPendingPromptHandler>();
        services.RemoveAll<IGetNextPendingPromptHandler>();
        services.AddScoped<IGetNextPendingPromptHandler, BreakableClaim>();
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, new AgentHubTests.CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<AgentHubTests.FakeSocket> ConnectAsync(Guid user, string machine, IReadOnlyList<string>? capabilities = null)
    {
        var socket = new AgentHubTests.FakeSocket();
        await _hub.ConnectAsync(user, Guid.NewGuid(), machine, capabilities ?? ContextAgent, socket, await _hub.ReadSwitchesAsync(user, Ct), Ct);
        return socket;
    }

    /// <summary>Stores a message without telling the hub, so only the next trigger (e.g. the heartbeat) sends it.</summary>
    private async Task StoreAsync(Guid user, string text)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, user == Ana ? "100" : "200", $"{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromSeconds(1));
    }

    private static List<JsonElement> Prompts(AgentHubTests.FakeSocket socket) =>
        [.. socket.Frames.Where(f => f.GetProperty("type").GetString() == "prompt")];

    private Task FrameAsync(Guid user, AgentHubTests.FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(user, socket, JsonSerializer.Serialize(frame), Ct);

    [Fact]
    public async Task A_user_whose_queue_fails_neither_breaks_their_connect_nor_stops_anyone_elses_heartbeat()
    {
        _broken.Add(Bob);
        var bob = await ConnectAsync(Bob, "bobs-pc");
        var ana = await ConnectAsync(Ana, "home");
        await StoreAsync(Bob, "bob's message");
        await StoreAsync(Ana, "ana's message");

        await _hub.TickAsync(Ct);

        Assert.Empty(Prompts(bob));
        Assert.Equal("ana's message", Assert.Single(Prompts(ana)).GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_session_missing_on_its_machine_brings_the_prompt_back_fresh_with_context_and_no_notice()
    {
        var home = await ConnectAsync(Ana, "home");
        await StoreAsync(Ana, "remember the blue folder");
        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, home, new { type = "reply", id = Prompts(home)[0].GetProperty("id").GetString(), text = "ok", sessionId = "s-home" });
        _clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAsync(Ana, "which folder?");
        await _hub.PromptQueuedAsync(Ana, Ct);
        var resumed = Prompts(home)[1];
        var noticesBefore = _channel.Sent.Count;

        await FrameAsync(Ana, home, new { type = "error", id = resumed.GetProperty("id").GetString(), message = AgentHub.SessionNotFoundErrorCode });

        Assert.Equal("s-home", resumed.GetProperty("sessionId").GetString());
        Assert.True(resumed.GetProperty("requeueOnMissingSession").GetBoolean());
        Assert.False(resumed.TryGetProperty("context", out _));
        var again = Prompts(home)[2];
        Assert.Equal(resumed.GetProperty("id").GetString(), again.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, again.GetProperty("sessionId").ValueKind);
        Assert.Contains(">remember the blue folder</turn>", again.GetProperty("context").GetString());
        Assert.False(again.TryGetProperty("requeueOnMissingSession", out _));
        Assert.Equal(noticesBefore, _channel.Sent.Count);
    }

    /// <summary>Ana's second message goes out to "home" resuming its session, marked for requeue.</summary>
    private async Task<(AgentHubTests.FakeSocket Home, JsonElement Resumed)> ResumedOnHomeAsync()
    {
        var home = await ConnectAsync(Ana, "home");
        await StoreAsync(Ana, "remember the blue folder");
        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, home, new { type = "reply", id = Prompts(home)[0].GetProperty("id").GetString(), text = "ok", sessionId = "s-home" });
        _clock.Advance(TimeSpan.FromSeconds(1));
        await StoreAsync(Ana, "which folder?");
        await _hub.PromptQueuedAsync(Ana, Ct);
        var resumed = Prompts(home)[1];
        Assert.True(resumed.GetProperty("requeueOnMissingSession").GetBoolean());
        return (home, resumed);
    }

    private List<string> SessionMachines() =>
        [.. _db.New().Set<ConversationSession>().Where(s => s.UserId == Ana).Select(s => s.Machine)];

    [Fact]
    public async Task The_missing_session_code_from_a_machine_not_carrying_the_prompt_neither_requeues_nor_forgets_a_session()
    {
        var (home, resumed) = await ResumedOnHomeAsync();
        var office = await ConnectAsync(Ana, "office");

        await FrameAsync(Ana, office, new { type = "error", id = resumed.GetProperty("id").GetString(), message = AgentHub.SessionNotFoundErrorCode });

        Assert.Equal(2, Prompts(home).Count);
        Assert.Empty(Prompts(office));
        Assert.Equal(["home"], SessionMachines());
    }

    [Fact]
    public async Task A_machine_renamed_while_its_prompt_runs_forgets_the_session_of_the_machine_the_prompt_went_to()
    {
        var (home, resumed) = await ResumedOnHomeAsync();
        await FrameAsync(Ana, home, new { type = "hello", agentVersion = "0.7.0", claudeVersion = "2", machine = "den", capabilities = ContextAgent });

        await FrameAsync(Ana, home, new { type = "error", id = resumed.GetProperty("id").GetString(), message = AgentHub.SessionNotFoundErrorCode });

        Assert.Empty(SessionMachines());
        var again = Prompts(home)[2];
        Assert.Equal(resumed.GetProperty("id").GetString(), again.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, again.GetProperty("sessionId").ValueKind);
    }

    [Fact]
    public async Task The_missing_session_code_for_a_prompt_not_marked_for_requeue_is_an_ordinary_failure()
    {
        // An older agent: no context capability, so its resumed prompts are never marked.
        var home = await ConnectAsync(Ana, "home", [AgentProtocol.CancelCapability]);
        await StoreAsync(Ana, "one");
        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, home, new { type = "reply", id = Prompts(home)[0].GetProperty("id").GetString(), text = "ok", sessionId = "s-home" });
        await StoreAsync(Ana, "two");
        await _hub.PromptQueuedAsync(Ana, Ct);
        var resumed = Prompts(home)[1];

        await FrameAsync(Ana, home, new { type = "error", id = resumed.GetProperty("id").GetString(), message = AgentHub.SessionNotFoundErrorCode });

        Assert.False(resumed.TryGetProperty("requeueOnMissingSession", out _));
        Assert.Equal(2, Prompts(home).Count);
        Assert.Contains(_channel.Sent, s => s.Item2 == AgentHub.AgentErrorText);
    }

    private sealed class BreakableClaim(GetNextPendingPromptHandler inner, HashSet<Guid> broken) : IGetNextPendingPromptHandler
    {
        public Task<GetNextPendingPromptResponse> ExecuteAsync(CancellationToken ct, GetNextPendingPromptRequest request) =>
            broken.Contains(request.UserId) ? throw new InvalidOperationException("this user's queue is broken") : inner.ExecuteAsync(ct, request);
    }
}
