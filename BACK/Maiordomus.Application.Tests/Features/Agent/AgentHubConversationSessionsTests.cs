using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>
/// The hub picks the machine before it claims a prompt, so the prompt carries that machine's own session; a resend after
/// the carrier left claims again for the new machine. Context fields go only to agents that announced <c>context</c>.
/// </summary>
public class AgentHubConversationSessionsTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly string[] ContextAgent = [AgentProtocol.CancelCapability, AgentProtocol.ProgressCapability, AgentProtocol.ContextCapability];

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly AgentHubTests.FakeChannel _channel = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubConversationSessionsTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, new AgentHubTests.CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ReceiveInboundMessageResponse> QueueAsync(string text)
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(Ana, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromSeconds(1));
        return result;
    }

    private async Task<AgentHubTests.FakeSocket> ConnectAsync(string machine, IReadOnlyList<string>? capabilities = null)
    {
        var socket = new AgentHubTests.FakeSocket();
        var switches = await _hub.ReadSwitchesAsync(Ana, Ct);
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), machine, capabilities ?? [], socket, switches, Ct);
        return socket;
    }

    private async Task ReplyAsync(AgentHubTests.FakeSocket socket, JsonElement prompt, string session, bool tainted = false)
    {
        await _hub.HandleFrameAsync(Ana, socket, JsonSerializer.Serialize(new
        {
            type = "reply", id = prompt.GetProperty("id").GetString(), text = "answer", sessionId = session, tainted
        }), Ct);
        _clock.Advance(TimeSpan.FromSeconds(1));
    }

    private static JsonElement LastPrompt(AgentHubTests.FakeSocket socket) => socket.Frames.Last(f => f.GetProperty("type").GetString() == "prompt");

    [Fact]
    public async Task An_older_agent_gets_the_prompt_frame_exactly_as_before()
    {
        await QueueAsync("hi");

        var socket = await ConnectAsync("home");

        var prompt = Assert.Single(socket.Frames);
        Assert.Equal(["type", "id", "conversationId", "text", "sessionId"], prompt.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task An_agent_announcing_context_on_its_upgrade_gets_it_with_the_prompt_sent_on_connect()
    {
        await QueueAsync("hi");

        var socket = await ConnectAsync("home", ContextAgent);

        var prompt = Assert.Single(socket.Frames);
        Assert.StartsWith("<maiordomus_context ", prompt.GetProperty("context").GetString());
        Assert.False(prompt.TryGetProperty("catchUp", out _));
        Assert.False(prompt.TryGetProperty("summaryDue", out _));
    }

    [Fact]
    public async Task Each_machine_resumes_only_its_own_session()
    {
        await QueueAsync("one");
        var home = await ConnectAsync("home", ContextAgent);
        await ReplyAsync(home, LastPrompt(home), "s-home");
        await _hub.DisconnectAsync(Ana, home);
        var laptop = await ConnectAsync("laptop", ContextAgent);

        await QueueAsync("two");
        await _hub.PromptQueuedAsync(Ana, Ct);

        var onLaptop = LastPrompt(laptop);
        Assert.Equal(JsonValueKind.Null, onLaptop.GetProperty("sessionId").ValueKind);
        Assert.Contains(">one</turn>", onLaptop.GetProperty("context").GetString());
        await ReplyAsync(laptop, onLaptop, "s-laptop");
        var sessions = (await _db.AllAsync<ConversationSession>()).ToDictionary(s => s.Machine, s => s.ClaudeSessionId);
        Assert.Equal("s-home", sessions["home"]);
        Assert.Equal("s-laptop", sessions["laptop"]);
    }

    [Fact]
    public async Task A_prompt_resent_after_its_carrier_left_carries_the_new_machines_session()
    {
        await QueueAsync("one");
        var laptop = await ConnectAsync("laptop", ContextAgent);
        await ReplyAsync(laptop, LastPrompt(laptop), "s-laptop");
        await _hub.DisconnectAsync(Ana, laptop);
        var home = await ConnectAsync("home", ContextAgent);
        await QueueAsync("two");
        await _hub.PromptQueuedAsync(Ana, Ct);
        var sentHome = LastPrompt(home);
        Assert.Equal(JsonValueKind.Null, sentHome.GetProperty("sessionId").ValueKind);
        laptop = await ConnectAsync("laptop", ContextAgent);

        await _hub.DisconnectAsync(Ana, home);

        var resent = LastPrompt(laptop);
        Assert.Equal(sentHome.GetProperty("id").GetString(), resent.GetProperty("id").GetString());
        Assert.Equal("s-laptop", resent.GetProperty("sessionId").GetString());
        await ReplyAsync(laptop, resent, "s-laptop");
        Assert.Equal(["laptop"], (await _db.AllAsync<ConversationSession>()).Select(s => s.Machine));
    }

    [Fact]
    public async Task The_relay_reports_the_in_flight_run_with_its_machine_and_starting_taint()
    {
        await QueueAsync("read my mail");
        var home = await ConnectAsync("home", ContextAgent);
        await ReplyAsync(home, LastPrompt(home), "s-home", tainted: true);
        await QueueAsync("summarize");
        await _hub.PromptQueuedAsync(Ana, Ct);

        var run = _hub.GetInFlightRun(Ana);

        Assert.Equal(new InFlightRun(Guid.Parse(LastPrompt(home).GetProperty("id").GetString()!), "home", StartedTainted: true), run);
        Assert.True(LastPrompt(home).GetProperty("sessionTainted").GetBoolean());
    }
}
