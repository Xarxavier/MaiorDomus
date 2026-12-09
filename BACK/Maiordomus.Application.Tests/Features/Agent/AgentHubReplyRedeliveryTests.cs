using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>
/// A reply the chat app provably did not get is kept and handed out again by the heartbeat once the chat app works, in
/// order and one attempt per user per tick; a reply that may have arrived is never sent again.
/// </summary>
public class AgentHubReplyRedeliveryTests
{
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeChannel _channel = new();
    private readonly CapturingLogger _log = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubReplyRedeliveryTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, _log);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> QueueAsync(string text = "q")
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(Ana, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result.MessageId;
    }

    private Task ReplyAsync(FakeSocket socket, Guid prompt, string text) =>
        _hub.HandleFrameAsync(Ana, socket, JsonSerializer.Serialize(new { type = "reply", id = prompt.ToString(), text, sessionId = "s" }), Ct);

    private async Task TickAsync()
    {
        await _hub.TickAsync(Ct);
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    private async Task<ConversationMessage[]> RepliesAsync() =>
        [.. (await _db.AllAsync<ConversationMessage>()).Where(m => m.Direction == ConversationMessageDirection.Outbound).OrderBy(m => m.CreatedAt)];

    [Fact]
    public async Task A_reply_that_did_not_get_through_goes_out_on_the_next_tick()
    {
        var prompt = await QueueAsync();
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);

        await ReplyAsync(socket, prompt, "the answer");
        Assert.Empty(_channel.Sent);
        Assert.Equal(ConversationMessageStatus.Pending, Assert.Single(await RepliesAsync()).Status);

        await TickAsync();

        Assert.Equal([("100", "the answer")], _channel.Sent);
        Assert.Equal(ConversationMessageStatus.Delivered, Assert.Single(await RepliesAsync()).Status);
        Assert.Contains(_log.Messages, m => m.Contains(Ana.ToString(), StringComparison.Ordinal) && m.Contains("100", StringComparison.Ordinal)
            && !m.Contains("the answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_reply_that_may_have_arrived_is_never_sent_again()
    {
        var prompt = await QueueAsync();
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.Failed);

        await ReplyAsync(socket, prompt, "the answer");
        await TickAsync();

        Assert.Single(_channel.DeliveryAttempts);
        Assert.Equal(ConversationMessageStatus.Failed, Assert.Single(await RepliesAsync()).Status);
        Assert.DoesNotContain(_log.Messages, m => m.Contains("the answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Replies_go_out_in_order_one_attempt_per_user_per_tick()
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        var first = await QueueAsync("one");
        await _hub.PromptQueuedAsync(Ana, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        await ReplyAsync(socket, first, "answer one");
        var second = await QueueAsync("two");
        await _hub.PromptQueuedAsync(Ana, Ct);

        // The second reply waits behind the first: not even tried.
        await ReplyAsync(socket, second, "answer two");
        Assert.Single(_channel.DeliveryAttempts);

        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        await TickAsync();
        Assert.Equal(["answer one", "answer one"], _channel.DeliveryAttempts.Select(a => a.Text));

        await TickAsync();
        await TickAsync();

        Assert.Equal(["answer one", "answer two"], _channel.Sent.Select(s => s.Text));
        Assert.Equal(4, _channel.DeliveryAttempts.Count);
    }

    [Fact]
    public async Task A_slow_chat_app_never_holds_the_heartbeat_and_two_ticks_never_overlap_for_a_user()
    {
        var prompt = await QueueAsync();
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        await ReplyAsync(socket, prompt, "the answer");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _channel.DeliveryGate = gate;

        // The first tick returns while its delivery still hangs in the chat app.
        await _hub.TickAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        // The redelivery runs in the background: wait until it is really inside the chat app before the second tick.
        await _channel.GateReached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // The second tick also returns at once, and does not start another delivery for the same user.
        await _hub.TickAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(2, _channel.DeliveryAttempts.Count);
        gate.SetResult();
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        // Any delivery the second tick had started would have run by now.
        Assert.Equal(2, _channel.DeliveryAttempts.Count);
        Assert.Single(_channel.Sent);
    }

    [Fact]
    public async Task During_an_outage_a_reply_logs_one_warning_then_debug_lines_and_one_info_when_it_arrives()
    {
        var prompt = await QueueAsync();
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        await ReplyAsync(socket, prompt, "the answer");

        await TickAsync();
        await TickAsync();
        await TickAsync();

        var failures = _log.Entries.Where(e => e.Message.StartsWith("Delivering a message to user", StringComparison.Ordinal)).ToList();
        Assert.Equal([LogLevel.Warning, LogLevel.Debug, LogLevel.Debug], failures.Select(f => f.Level));
        Assert.All(failures, f => Assert.False(f.WithException));
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("after earlier failures", StringComparison.Ordinal));
        Assert.Equal([("100", "the answer")], _channel.Sent);
    }

    [Fact]
    public async Task While_replies_wait_their_number_and_oldest_age_are_logged_every_ten_minutes()
    {
        var prompt = await QueueAsync();
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        for (var i = 0; i < 10; i++)
        {
            _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        }

        await ReplyAsync(socket, prompt, "the answer");
        await TickAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await TickAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await TickAsync();

        var gauges = _log.Messages.Where(m => m.Contains("undelivered repl", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, gauges.Count);
        Assert.StartsWith("1 undelivered", gauges[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_notice_never_overtakes_an_undelivered_reply()
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        var first = await QueueAsync("one");
        await _hub.PromptQueuedAsync(Ana, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        await ReplyAsync(socket, first, "answer one");
        var second = await QueueAsync("two");
        await _hub.PromptQueuedAsync(Ana, Ct);

        await _hub.HandleFrameAsync(Ana, socket, JsonSerializer.Serialize(new { type = "error", id = second.ToString(), message = "msnAgentClaudeFailed" }), Ct);
        await TickAsync();

        // The error notice was skipped: shown now it would come before the answer the user has not seen yet.
        Assert.Equal(["answer one"], _channel.Sent.Select(s => s.Text));
    }

    [Fact]
    public async Task A_reply_undelivered_for_too_long_is_given_up_and_logged_without_its_text()
    {
        var prompt = await QueueAsync();
        var socket = new FakeSocket();
        await _hub.ConnectAsync(Ana, Guid.NewGuid(), socket, Ct);
        _channel.Deliveries.Enqueue(ChatDelivery.NotSent);
        await ReplyAsync(socket, prompt, "the answer");

        _clock.Advance(GetUndeliveredRepliesHandler.MaxAge);
        await TickAsync();

        // The user is told once (best-effort); the reply itself never goes out.
        Assert.Equal([("100", AgentHub.GivenUpText)], _channel.Sent);
        await TickAsync();
        Assert.Single(_channel.Sent);
        Assert.Equal(ConversationMessageStatus.Failed, Assert.Single(await RepliesAsync()).Status);
        Assert.Contains(_log.Messages, m => m.Contains("given up", StringComparison.Ordinal) && m.Contains(Ana.ToString(), StringComparison.Ordinal));
        Assert.DoesNotContain(_log.Messages, m => m.Contains("the answer", StringComparison.Ordinal));
    }
}
