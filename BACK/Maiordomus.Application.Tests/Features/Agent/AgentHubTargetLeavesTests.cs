using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ReleasePrompt;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>
/// The hub picks the target machine, then claims the prompt for it. When the target leaves inside that window (after the
/// claim, before the send), the claim is given back and the prompt is claimed again for a machine still live, with that
/// machine's own session; one pump tries at most three targets. Deterministic: the target is disconnected from inside the
/// claim handler, whose removal is synchronous.
/// </summary>
public class AgentHubTargetLeavesTests
{
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;
    private readonly Steering _steering = new();
    private readonly Dictionary<string, AgentHubTests.FakeSocket> _sockets = [];

    public AgentHubTargetLeavesTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddSingleton(_steering);
        services.AddScoped<GetNextPendingPromptHandler>();
        services.AddScoped<ReleasePromptHandler>();
        services.RemoveAll<IGetNextPendingPromptHandler>();
        services.AddScoped<IGetNextPendingPromptHandler, LeavingTargetClaim>();
        services.RemoveAll<IReleasePromptHandler>();
        services.AddScoped<IReleasePromptHandler, CountingRelease>();
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [new AgentHubTests.FakeChannel()], _clock, new AgentHubTests.CapturingLogger());
        _steering.Leave = machine => _ = _hub.DisconnectAsync(Ana, _sockets[machine]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Ana's conversation, with a session already kept for <paramref name="machine"/>.</summary>
    private async Task SessionOnAsync(string machine, string session)
    {
        var conversation = Guid.NewGuid();
        await _db.AddAsync(
            new User { Id = Ana, Email = "ana@example.com", CreatedAt = _clock.GetUtcNow() },
            new Conversation
            {
                Id = conversation, UserId = Ana, Channel = ConversationChannels.Telegram, ExternalChatId = "100",
                CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
            },
            new ConversationSession
            {
                ConversationId = conversation, Machine = machine, UserId = Ana, ClaudeSessionId = session,
                LastTurnAt = _clock.GetUtcNow(), CreatedAt = _clock.GetUtcNow(), UpdatedAt = _clock.GetUtcNow()
            });
        _clock.Advance(TimeSpan.FromSeconds(1));
    }

    private async Task ConnectAsync(params string[] machines)
    {
        foreach (var machine in machines)
        {
            var socket = new AgentHubTests.FakeSocket();
            _sockets[machine] = socket;
            await _hub.ConnectAsync(Ana, Guid.NewGuid(), machine, [AgentProtocol.ContextCapability], socket, await _hub.ReadSwitchesAsync(Ana, Ct), Ct);
        }
    }

    private async Task<Guid> QueueAsync(string text)
    {
        await using var scope = _services.CreateAsyncScope();
        var queued = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>()
            .ExecuteAsync(Ct, new ReceiveInboundMessageRequest(Ana, ConversationChannels.Telegram, "100", "100:1", text));
        _clock.Advance(TimeSpan.FromSeconds(1));
        return queued.MessageId;
    }

    private List<System.Text.Json.JsonElement> Prompts(string machine) =>
        [.. _sockets[machine].Frames.Where(f => f.GetProperty("type").GetString() == "prompt")];

    [Fact]
    public async Task A_target_that_leaves_after_the_claim_gives_it_back_and_the_next_machine_gets_it_once_with_its_own_session()
    {
        await SessionOnAsync("laptop", "s-laptop");
        await ConnectAsync("home", "laptop");
        var prompt = await QueueAsync("hi");
        _steering.Leaves = 1;

        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.Equal(["home", "laptop"], _steering.Claims);
        Assert.Equal([prompt], _steering.Released);
        Assert.Empty(Prompts("home"));
        var sent = Assert.Single(Prompts("laptop"));
        Assert.Equal(prompt.ToString(), sent.GetProperty("id").GetString());
        Assert.Equal("s-laptop", sent.GetProperty("sessionId").GetString());
        Assert.Equal(ConversationMessageStatus.Delivered, (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == prompt).Status);
    }

    [Fact]
    public async Task One_pump_tries_at_most_three_targets_and_leaves_the_prompt_pending_for_the_next_trigger()
    {
        await SessionOnAsync("m4", "s-4");
        await ConnectAsync("m1", "m2", "m3", "m4");
        var prompt = await QueueAsync("hi");
        _steering.Leaves = 3;

        // Bounded: a fourth attempt in this pump would pick m4 and send it.
        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.Equal(["m1", "m2", "m3"], _steering.Claims);
        Assert.Equal([prompt, prompt, prompt], _steering.Released);
        Assert.Empty(Prompts("m4"));
        Assert.Equal(ConversationMessageStatus.Pending, (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == prompt).Status);

        await _hub.TickAsync(Ct);

        var sent = Assert.Single(Prompts("m4"));
        Assert.Equal("s-4", sent.GetProperty("sessionId").GetString());
        Assert.Equal([prompt, prompt, prompt], _steering.Released);
    }

    public sealed class Steering
    {
        /// <summary>How many more claims that return a prompt make their target leave.</summary>
        public int Leaves { get; set; }

        public Action<string> Leave { get; set; } = _ => { };

        /// <summary>The target machine of every claim that returned a prompt.</summary>
        public List<string?> Claims { get; } = [];

        public List<Guid> Released { get; } = [];
    }

    private sealed class LeavingTargetClaim(GetNextPendingPromptHandler inner, Steering steering) : IGetNextPendingPromptHandler
    {
        public async Task<GetNextPendingPromptResponse> ExecuteAsync(CancellationToken ct, GetNextPendingPromptRequest request)
        {
            var response = await inner.ExecuteAsync(ct, request);
            if (response.Prompt is not null)
            {
                steering.Claims.Add(request.Machine);
                if (steering.Leaves > 0)
                {
                    steering.Leaves--;
                    // Removal is synchronous: the target is gone before the hub checks it again.
                    steering.Leave(request.Machine!);
                }
            }

            return response;
        }
    }

    private sealed class CountingRelease(ReleasePromptHandler inner, Steering steering) : IReleasePromptHandler
    {
        public Task<bool> ExecuteAsync(CancellationToken ct, ReleasePromptRequest request)
        {
            steering.Released.Add(request.PromptId);
            return inner.ExecuteAsync(ct, request);
        }
    }
}
