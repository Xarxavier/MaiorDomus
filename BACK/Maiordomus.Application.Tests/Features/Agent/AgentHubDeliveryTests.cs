using System.Collections.Concurrent;
using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>A prompt goes out once and is answered in chat once, whatever machines connect or leave meanwhile.</summary>
public class AgentHubDeliveryTests
{
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeChannel _channel = new();
    private readonly ClaimGate _gate = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubDeliveryTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        services.AddScoped<IGetNextPendingPromptHandler>(sp =>
            new GatedNext(new GetNextPendingPromptHandler(sp.GetRequiredService<IMaiordomusDb>(), _clock), _gate));
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, new CapturingLogger());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ReceiveInboundMessageResponse> QueueAsync(string text)
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(Ana, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result;
    }

    private async Task SelectAsync(string machine)
    {
        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISaveSelectionHandler>().ExecuteAsync(Ct, new SaveSelectionRequest(Ana, WorkspaceMode.Assistant, machine, null));
    }

    private static int Prompts(FakeSocket socket) => socket.Frames.Count(f => f.GetProperty("type").GetString() == "prompt");

    [Fact]
    public async Task A_machine_connecting_while_a_prompt_is_claimed_does_not_get_it_a_second_time()
    {
        var desk = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", desk, Ct);
        await SelectAsync("laptop");
        await QueueAsync("hi");

        _gate.Armed = 1;
        var queued = Task.Run(() => _hub.PromptQueuedAsync(Ana, Ct), Ct);
        await _gate.Claimed.Task; // claimed in the database, not sent yet
        var laptop = new FakeSocket();
        var connecting = _hub.ConnectAsync(Ana, Guid.NewGuid(), "laptop", laptop, Ct);
        _gate.Release.SetResult();
        await queued;
        await connecting;

        Assert.Equal(1, Prompts(desk) + Prompts(laptop));
    }

    [Fact]
    public async Task A_prompt_claimed_while_its_only_machine_leaves_goes_back_to_the_queue()
    {
        var desk = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", desk, Ct);
        var queuedPrompt = await QueueAsync("hi");

        _gate.Armed = 1;
        var queued = Task.Run(() => _hub.PromptQueuedAsync(Ana, Ct), Ct);
        await _gate.Claimed.Task;
        await _hub.DisconnectAsync(Ana, desk);
        _gate.Release.SetResult();
        await queued;

        var stored = (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == queuedPrompt.MessageId);
        Assert.Equal(ConversationMessageStatus.Pending, stored.Status);
        Assert.Equal(0, Prompts(desk));

        _clock.Advance(GetNextPendingPromptHandler.InFlightTimeout);
        var laptop = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "laptop", laptop, Ct);

        // Still a fresh prompt for the next machine, not one failed by the in-flight timeout.
        Assert.Equal(1, Prompts(laptop));
        Assert.Empty(_channel.Sent);
    }

    [Fact]
    public async Task Two_replies_to_the_same_prompt_at_once_are_recorded_once()
    {
        var desk = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", desk, Ct);
        var prompt = await QueueAsync("hi");
        await _hub.PromptQueuedAsync(Ana, Ct);
        Assert.Equal(1, Prompts(desk));

        using var barrier = new Barrier(2);
        var open = _db.With(new FirstReadBarrier<ConversationMessage>(barrier));
        var request = new RecordAgentReplyRequest(Ana, prompt.MessageId, "answer", "s-1");
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await using var db = open();
            return await new RecordAgentReplyHandler(db, _clock).ExecuteAsync(Ct, request);
        }, Ct)));

        Assert.Single(results, r => r is not null);
        Assert.Single(await _db.AllAsync<ConversationMessage>(), m => m.Direction == ConversationMessageDirection.Outbound);
    }

    [Fact]
    public async Task Duplicate_replies_from_two_sockets_reach_the_chat_once()
    {
        var desk = new FakeSocket();
        var laptop = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", desk, Ct);
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "laptop", laptop, Ct);
        var prompt = await QueueAsync("hi");
        await _hub.PromptQueuedAsync(Ana, Ct);
        var reply = JsonSerializer.Serialize(new { type = "reply", id = prompt.MessageId.ToString(), text = "answer", sessionId = "s-1" });

        await Task.WhenAll(
            Task.Run(() => _hub.HandleFrameAsync(Ana, desk, reply, Ct), Ct),
            Task.Run(() => _hub.HandleFrameAsync(Ana, laptop, reply, Ct), Ct));

        Assert.Equal([("100", "answer")], _channel.Sent);
    }

    [Fact]
    public async Task Pending_terminal_commands_of_a_connection_are_forgotten_when_it_drops()
    {
        var desk = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "desk", desk, Ct);
        await _hub.HandleFrameAsync(Ana, desk, JsonSerializer.Serialize(new
        {
            type = "bridge_tabs",
            tabs = new[] { new { tabId = "12-1", title = "api", cwd = "/somewhere", focused = false, claude = new { state = "idle" }, remote = true } },
        }), Ct);
        Assert.Equal(BridgeCommandOutcome.Sent, await _hub.SendBridgeCommandAsync(Ana, "desk", BridgeCommand.Clear("12-1"), Ct));
        Assert.Equal(1, _hub.PendingCommandCount);

        await _hub.DisconnectAsync(Ana, desk);

        Assert.Equal(0, _hub.PendingCommandCount);
    }

    /// <summary>
    /// Machines connect, replace each other and leave from parallel workers while prompts are queued.
    /// The seed fixes which machine each step touches; the interleaving still varies, so the checks are
    /// invariants: a prompt is never running on two live sockets at once, and every prompt is answered
    /// in chat exactly once.
    /// </summary>
    [Fact]
    public async Task Parallel_machines_answer_every_prompt_exactly_once()
    {
        const int PromptCount = 30;
        var violations = new ConcurrentBag<string>();
        var holders = new ConcurrentDictionary<string, ConcurrentDictionary<AutoSocket, byte>>();

        async Task OnPrompt(AutoSocket socket, string id)
        {
            await socket.Serial.WaitAsync(Ct);
            try
            {
                var running = holders.GetOrAdd(id, _ => new(ReferenceEqualityComparer.Instance));
                running.TryAdd(socket, 0);
                if (running.Keys.Count(s => !s.Closed) > 1)
                {
                    violations.Add($"prompt {id} on several live sockets");
                }

                await Task.Delay(2, Ct);
                if (!socket.Closed)
                {
                    await _hub.HandleFrameAsync(Ana, socket, JsonSerializer.Serialize(new { type = "reply", id, text = "ok:" + id, sessionId = "s" }), Ct);
                }

                running.TryRemove(socket, out _);
            }
            finally
            {
                socket.Serial.Release();
            }
        }

        for (var i = 0; i < PromptCount; i++)
        {
            await QueueAsync($"m{i}");
        }

        var machines = new[] { "desk", "laptop", "nas" };
        var current = new ConcurrentDictionary<string, AutoSocket>();
        var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            var random = new Random(1234 + worker);
            for (var step = 0; step < 30; step++)
            {
                var name = machines[random.Next(machines.Length)];
                if (random.Next(2) == 0)
                {
                    var socket = new AutoSocket(OnPrompt);
                    await _hub.ConnectAsync(Ana, Guid.NewGuid(), name, socket, Ct);
                    // Like the real endpoint, a socket can only be dropped once its connect has returned.
                    current[name] = socket;
                }
                else if (current.TryRemove(name, out var socket))
                {
                    socket.Closed = true;
                    await _hub.DisconnectAsync(Ana, socket);
                }

                await _hub.PromptQueuedAsync(Ana, Ct);
            }
        }, Ct)).ToArray();
        await Task.WhenAll(workers);

        var stable = new AutoSocket(OnPrompt);
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), "final", stable, Ct);
        for (var i = 0; i < 500 && AnsweredCount() < PromptCount; i++)
        {
            await _hub.TickAsync(Ct);
            await Task.Delay(10, Ct);
        }

        Assert.Empty(violations);
        Assert.Equal(PromptCount, AnsweredCount());
        lock (_channel.Sent)
        {
            Assert.Equal(PromptCount, _channel.Sent.Count);
            Assert.Equal(PromptCount, _channel.Sent.Select(s => s.Text).Distinct().Count());
        }
    }

    private int AnsweredCount()
    {
        using var db = _db.New();
        return db.Set<ConversationMessage>().Count(m => m.Direction == ConversationMessageDirection.Inbound && m.Status == ConversationMessageStatus.Answered);
    }

    /// <summary>Holds the first claimed prompt after it is claimed in the database and before the hub sends it.</summary>
    private sealed class GatedNext(IGetNextPendingPromptHandler inner, ClaimGate gate) : IGetNextPendingPromptHandler
    {
        public async Task<GetNextPendingPromptResponse> ExecuteAsync(CancellationToken ct, GetNextPendingPromptRequest request)
        {
            var result = await inner.ExecuteAsync(ct, request);
            if (result.Prompt is not null && Interlocked.Exchange(ref gate.Armed, 0) == 1)
            {
                gate.Claimed.SetResult();
                await gate.Release.Task;
            }

            return result;
        }
    }

    private sealed class ClaimGate
    {
        public int Armed;
        public TaskCompletionSource Claimed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>An agent that answers each prompt it gets, one at a time, unless it was closed meanwhile.</summary>
    private sealed class AutoSocket(Func<AutoSocket, string, Task> onPrompt) : IAgentSocket
    {
        public volatile bool Closed;

        public SemaphoreSlim Serial { get; } = new(1, 1);

        public Task SendAsync(string json, CancellationToken ct)
        {
            var root = JsonDocument.Parse(json).RootElement;
            if (root.GetProperty("type").GetString() == "prompt")
            {
                var id = root.GetProperty("id").GetString()!;
                _ = Task.Run(() => onPrompt(this, id), ct);
            }

            return Task.CompletedTask;
        }

        public Task CloseAsync(AgentCloseStatus status, string reason, CancellationToken ct)
        {
            Closed = true;
            return Task.CompletedTask;
        }
    }
}
