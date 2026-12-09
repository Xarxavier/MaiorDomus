using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Tests.Features.Agent;

public class AgentHubTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeChannel _channel = new();
    private readonly CapturingLogger _log = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, _log);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<ReceiveInboundMessageResponse> QueueAsync(Guid user, string text, string chat = "100")
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, chat, $"{chat}:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result;
    }

    private async Task<FakeSocket> ConnectAsync(Guid user, Guid? tokenId = null)
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(user, tokenId ?? Guid.NewGuid(), socket, Ct);
        return socket;
    }

    private Task FrameAsync(Guid user, FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(user, socket, JsonSerializer.Serialize(frame), Ct);

    private async Task<ConversationMessage> MessageAsync(Guid id) =>
        (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == id);

    [Fact]
    public async Task On_connect_pending_prompts_are_sent_one_at_a_time_in_order()
    {
        var first = await QueueAsync(Ana, "one");
        var second = await QueueAsync(Ana, "two");

        var socket = await ConnectAsync(Ana);

        var prompt = Assert.Single(socket.Frames);
        Assert.Equal("prompt", prompt.GetProperty("type").GetString());
        Assert.Equal(first.MessageId.ToString(), prompt.GetProperty("id").GetString());
        Assert.Equal(first.ConversationId.ToString(), prompt.GetProperty("conversationId").GetString());
        Assert.Equal("one", prompt.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, prompt.GetProperty("sessionId").ValueKind);

        await FrameAsync(Ana, socket, new { type = "reply", id = first.MessageId.ToString(), text = "answer one", sessionId = "s-1" });

        Assert.Equal([("100", "answer one")], _channel.Sent);
        Assert.Equal(2, socket.Frames.Count);
        var next = socket.Frames[1];
        Assert.Equal(second.MessageId.ToString(), next.GetProperty("id").GetString());
        Assert.Equal("s-1", next.GetProperty("sessionId").GetString());
        Assert.Equal(ConversationMessageStatus.Answered, (await MessageAsync(first.MessageId)).Status);
        Assert.Equal(ConversationMessageStatus.Delivered, (await MessageAsync(second.MessageId)).Status);
    }

    [Fact]
    public async Task A_queued_prompt_is_sent_at_once_to_a_connected_agent()
    {
        var socket = await ConnectAsync(Ana);
        var queued = await QueueAsync(Ana, "hi");

        var online = await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.True(online);
        Assert.Equal(queued.MessageId.ToString(), Assert.Single(socket.Frames).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_queued_prompt_waits_while_the_agent_is_offline()
    {
        var queued = await QueueAsync(Ana, "hi");

        Assert.False(await _hub.PromptQueuedAsync(Ana, Ct));
        Assert.Equal(ConversationMessageStatus.Pending, (await MessageAsync(queued.MessageId)).Status);
    }

    [Fact]
    public async Task Another_users_prompts_never_reach_this_agent()
    {
        await QueueAsync(Bob, "bob's", chat: "200");

        var socket = await ConnectAsync(Ana);

        Assert.Empty(socket.Frames);
    }

    [Fact]
    public async Task A_reply_to_another_users_prompt_is_ignored()
    {
        var bobs = await QueueAsync(Bob, "bob's", chat: "200");
        var bobSocket = await ConnectAsync(Bob);
        var anaSocket = await ConnectAsync(Ana);

        await FrameAsync(Ana, anaSocket, new { type = "reply", id = bobs.MessageId.ToString(), text = "stolen", sessionId = "x" });

        Assert.Empty(_channel.Sent);
        Assert.Equal(ConversationMessageStatus.Delivered, (await MessageAsync(bobs.MessageId)).Status);
        Assert.Single(bobSocket.Frames);
    }

    [Fact]
    public async Task Hello_and_disconnect_drive_the_presence()
    {
        Assert.Equal(new AgentPresence(false, null, null), _hub.GetPresence(Ana));
        var socket = await ConnectAsync(Ana);
        await FrameAsync(Ana, socket, new { type = "hello", agentVersion = "0.1.0", claudeVersion = "2.1" });

        var online = _hub.GetPresence(Ana);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _hub.DisconnectAsync(Ana, socket);

        Assert.Equal(new AgentPresence(true, TestClock.DefaultStart, "0.1.0"), online);
        Assert.Equal(new AgentPresence(false, _clock.GetUtcNow(), "0.1.0"), _hub.GetPresence(Ana));
        Assert.Equal(new AgentPresence(false, null, null), _hub.GetPresence(Bob));
    }

    [Fact]
    public async Task A_new_connection_replaces_the_old_one_which_is_closed_and_ignored()
    {
        var old = await ConnectAsync(Ana);
        var current = await ConnectAsync(Ana);
        var queued = await QueueAsync(Ana, "hi");

        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, old, new { type = "reply", id = queued.MessageId.ToString(), text = "from the old socket", sessionId = "s" });
        await _hub.DisconnectAsync(Ana, old);

        Assert.Equal(AgentHub.ReplacedReason, old.ClosedWith);
        Assert.Null(current.ClosedWith);
        Assert.Empty(old.Frames);
        Assert.Single(current.Frames);
        Assert.Empty(_channel.Sent);
        Assert.True(_hub.GetPresence(Ana).Online);
    }

    [Fact]
    public async Task An_in_flight_prompt_is_sent_again_after_a_reconnect()
    {
        var queued = await QueueAsync(Ana, "hi");
        var first = await ConnectAsync(Ana);
        await _hub.DisconnectAsync(Ana, first);

        var second = await ConnectAsync(Ana);

        Assert.Equal(queued.MessageId.ToString(), Assert.Single(second.Frames).GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_agent_error_fails_the_prompt_tells_the_user_and_sends_the_next()
    {
        var first = await QueueAsync(Ana, "one");
        var second = await QueueAsync(Ana, "two");
        var socket = await ConnectAsync(Ana);

        await FrameAsync(Ana, socket, new { type = "error", id = first.MessageId.ToString(), message = "msnAgentClaudeFailed" });

        Assert.Equal(ConversationMessageStatus.Failed, (await MessageAsync(first.MessageId)).Status);
        Assert.Equal([("100", AgentHub.AgentErrorText)], _channel.Sent);
        Assert.Equal(second.MessageId.ToString(), socket.Frames[1].GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("msnAgentClaudeTimeout", "msnAgentClaudeTimeout")]
    [InlineData("msnAgentClaudeOutputTooLarge", "msnAgentClaudeOutputTooLarge")]
    [InlineData("Claude said: rm -rf /", "msnAgentClaudeFailed")]
    [InlineData("msnFake\nINFO forged log line", "msnAgentClaudeFailed")]
    [InlineData("msn_with_underscores", "msnAgentClaudeFailed")]
    [InlineData("", "msnAgentClaudeFailed")]
    [InlineData(null, "msnAgentClaudeFailed")]
    public void Only_msn_codes_from_the_agent_are_accepted(string? message, string expected)
    {
        Assert.Equal(expected, AgentHub.ErrorCodeOf(message));
    }

    [Fact]
    public void An_overlong_msn_code_is_not_accepted()
    {
        Assert.Equal("msnAgentClaudeFailed", AgentHub.ErrorCodeOf("msn" + new string('A', 300)));
    }

    [Fact]
    public async Task A_huge_agent_error_message_is_never_logged_whole_and_still_fails_the_prompt()
    {
        var queued = await QueueAsync(Ana, "one");
        var socket = await ConnectAsync(Ana);
        var huge = "leaked claude output " + new string('x', 10_000);

        await FrameAsync(Ana, socket, new { type = "error", id = queued.MessageId.ToString(), message = huge });

        Assert.Equal(ConversationMessageStatus.Failed, (await MessageAsync(queued.MessageId)).Status);
        Assert.Equal([("100", AgentHub.AgentErrorText)], _channel.Sent);
        Assert.All(_log.Messages, m => Assert.True(m.Length < 500, $"log line of {m.Length} chars"));
        Assert.Contains(_log.Messages, m => m.Contains("msnAgentClaudeFailed"));
    }

    [Fact]
    public async Task The_heartbeat_pings_and_fails_a_prompt_stuck_for_ten_minutes()
    {
        var first = await QueueAsync(Ana, "one");
        var second = await QueueAsync(Ana, "two");
        var socket = await ConnectAsync(Ana);

        await _hub.TickAsync(Ct);
        Assert.Equal(["prompt", "ping"], socket.Frames.Select(f => f.GetProperty("type").GetString()));
        Assert.Empty(_channel.Sent);

        _clock.Advance(GetNextPendingPromptHandler.InFlightTimeout);
        await _hub.TickAsync(Ct);
        // The timeout notice goes out in the background, off the heartbeat.
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(ConversationMessageStatus.Failed, (await MessageAsync(first.MessageId)).Status);
        Assert.Equal([("100", AgentHub.TimedOutText)], _channel.Sent);
        Assert.Equal(["prompt", "ping", "ping", "prompt"], socket.Frames.Select(f => f.GetProperty("type").GetString()));
        Assert.Equal(second.MessageId.ToString(), socket.Frames[3].GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_prompt_sent_to_the_agent_shows_the_working_indicator_on_its_chat()
    {
        var queued = await QueueAsync(Ana, "hi", chat: "321");

        await ConnectAsync(Ana);

        Assert.Equal([(Ana, queued.MessageId, "321", false)], _channel.Working);
        Assert.Empty(_channel.Sent);
    }

    [Fact]
    public async Task A_queued_prompt_of_an_offline_agent_shows_no_working_indicator()
    {
        await QueueAsync(Ana, "hi");

        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.Empty(_channel.Working);
    }

    [Fact]
    public async Task The_working_indicator_is_stopped_before_the_reply_is_sent()
    {
        var queued = await QueueAsync(Ana, "hi");
        var socket = await ConnectAsync(Ana);

        await FrameAsync(Ana, socket, new { type = "reply", id = queued.MessageId.ToString(), text = "answer", sessionId = "s-1" });

        Assert.Equal(["work:100", "stop:100", "send:100"], _channel.Calls);
        Assert.Empty(_channel.Reactions);
    }

    [Fact]
    public async Task An_agent_error_stops_the_indicator_and_reacts_sad_on_the_users_message()
    {
        var queued = await QueueAsync(Ana, "hi");
        var socket = await ConnectAsync(Ana);
        var channelMessageId = (await MessageAsync(queued.MessageId)).ChannelMessageId;

        await FrameAsync(Ana, socket, new { type = "error", id = queued.MessageId.ToString(), message = "msnAgentClaudeFailed" });

        Assert.Equal(["work:100", "stop:100", "send:100", "react:100"], _channel.Calls);
        Assert.Equal([("100", channelMessageId!, AgentHub.FailedReaction)], _channel.Reactions);
        Assert.Equal([("100", AgentHub.AgentErrorText)], _channel.Sent);
    }

    [Fact]
    public async Task A_prompt_that_times_out_stops_the_indicator_and_reacts_sad_on_the_users_message()
    {
        var queued = await QueueAsync(Ana, "hi");
        await ConnectAsync(Ana);
        var channelMessageId = (await MessageAsync(queued.MessageId)).ChannelMessageId;

        _clock.Advance(GetNextPendingPromptHandler.InFlightTimeout);
        await _hub.TickAsync(Ct);
        // The timeout notice goes out in the background, off the heartbeat.
        await _hub.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(["work:100", "stop:100", "send:100", "react:100"], _channel.Calls);
        Assert.Equal([("100", channelMessageId!, AgentHub.FailedReaction)], _channel.Reactions);
        Assert.Equal([("100", AgentHub.TimedOutText)], _channel.Sent);
    }

    [Fact]
    public void The_failed_reaction_is_one_telegram_accepts()
    {
        Assert.Contains(AgentHub.FailedReaction, Maiordomus.Application.Features.Conversations.ReactToCurrentMessage.ReactionEmojis.Allowed);
    }

    [Fact]
    public async Task Pong_updates_last_seen()
    {
        var socket = await ConnectAsync(Ana);
        _clock.Advance(TimeSpan.FromSeconds(30));

        await FrameAsync(Ana, socket, new { type = "pong" });

        Assert.Equal(_clock.GetUtcNow(), _hub.GetPresence(Ana).LastSeenAt);
    }

    [Fact]
    public async Task Reset_reaches_the_connected_agent()
    {
        var conversationId = Guid.NewGuid();
        var socket = await ConnectAsync(Ana);

        await _hub.ResetAsync(Ana, conversationId, Ct);
        await _hub.ResetAsync(Bob, conversationId, Ct);

        var reset = Assert.Single(socket.Frames);
        Assert.Equal("reset", reset.GetProperty("type").GetString());
        Assert.Equal(conversationId.ToString(), reset.GetProperty("conversationId").GetString());
    }

    [Fact]
    public async Task Revoking_a_token_closes_only_its_socket_and_leaves_the_prompt_for_the_next_connection()
    {
        var anaToken = Guid.NewGuid();
        var queued = await QueueAsync(Ana, "hi");
        var anaSocket = await ConnectAsync(Ana, anaToken);
        var bobSocket = await ConnectAsync(Bob);

        await _hub.DisconnectTokenAsync(anaToken, Ct);
        // A late reply on the revoked socket is not trusted any more.
        await FrameAsync(Ana, anaSocket, new { type = "reply", id = queued.MessageId.ToString(), text = "late", sessionId = "s" });

        Assert.Equal(AgentHub.RevokedReason, anaSocket.ClosedWith);
        Assert.Equal(AgentCloseStatus.Normal, anaSocket.ClosedStatus);
        Assert.Null(bobSocket.ClosedWith);
        Assert.False(_hub.GetPresence(Ana).Online);
        Assert.True(_hub.GetPresence(Bob).Online);
        // Revoking is the user's own doing: no "I'll continue when it reconnects".
        Assert.Empty(_channel.Sent);
        Assert.Equal(ConversationMessageStatus.Delivered, (await MessageAsync(queued.MessageId)).Status);
        Assert.False(await _hub.PromptQueuedAsync(Ana, Ct));

        var next = await ConnectAsync(Ana);
        Assert.Equal(queued.MessageId.ToString(), Assert.Single(next.Frames).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Revoking_a_token_without_a_live_socket_changes_nothing()
    {
        var socket = await ConnectAsync(Ana);

        await _hub.DisconnectTokenAsync(Guid.NewGuid(), Ct);

        Assert.Null(socket.ClosedWith);
        Assert.True(_hub.GetPresence(Ana).Online);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"type\":\"reply\",\"id\":\"not-a-guid\",\"text\":\"x\",\"sessionId\":\"s\"}")]
    [InlineData("{\"type\":\"launch\"}")]
    public async Task Malformed_or_unknown_frames_are_ignored(string json)
    {
        var socket = await ConnectAsync(Ana);

        await _hub.HandleFrameAsync(Ana, socket, json, Ct);

        Assert.Empty(socket.Frames);
        Assert.Null(socket.ClosedWith);
        Assert.Empty(_channel.Sent);
    }

    /// <summary>
    /// Records what the hub sends. The Work switch every connect carries (<c>work_enabled</c> / <c>work_disabled</c>)
    /// goes to <see cref="WorkStates"/>, so <see cref="Frames"/> holds the traffic each test is about.
    /// </summary>
    public sealed class FakeSocket : IAgentSocket
    {
        public List<JsonElement> Frames { get; } = [];
        public List<bool> WorkStates { get; } = [];
        public string? ClosedWith { get; private set; }
        public AgentCloseStatus? ClosedStatus { get; private set; }

        public Task SendAsync(string json, CancellationToken ct)
        {
            var frame = JsonDocument.Parse(json).RootElement.Clone();
            switch (frame.GetProperty("type").GetString())
            {
                case "work_enabled":
                    WorkStates.Add(true);
                    break;
                case "work_disabled":
                    WorkStates.Add(false);
                    break;
                default:
                    Frames.Add(frame);
                    break;
            }

            return Task.CompletedTask;
        }

        public Task CloseAsync(AgentCloseStatus status, string reason, CancellationToken ct)
        {
            ClosedWith = reason;
            ClosedStatus = status;
            return Task.CompletedTask;
        }
    }

    public sealed class FakeChannel : IChatChannel
    {
        public string Name => ConversationChannels.Telegram;
        public List<(string ChatId, string Text)> Sent { get; } = [];

        public Task<bool> SendAsync(string externalChatId, string text, CancellationToken ct)
        {
            lock (Sent)
            {
                Sent.Add((externalChatId, text));
                Calls.Add($"send:{externalChatId}");
            }

            return Task.FromResult(true);
        }

        /// <summary>Outcomes of the next deliveries, in order; once empty every delivery succeeds.</summary>
        public Queue<ChatDelivery> Deliveries { get; } = new();

        /// <summary>Every delivery attempt (failed ones included), in order.</summary>
        public List<(string ChatId, string Text)> DeliveryAttempts { get; } = [];

        /// <summary>When set, each delivery waits for it before it is decided.</summary>
        public TaskCompletionSource? DeliveryGate { get; set; }

        /// <summary>Completed when a delivery (already recorded in <see cref="DeliveryAttempts"/>) starts waiting on <see cref="DeliveryGate"/>.</summary>
        public TaskCompletionSource GateReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatDelivery> DeliverAsync(string externalChatId, string text, CancellationToken ct)
        {
            ChatDelivery outcome;
            TaskCompletionSource? gate;
            lock (Sent)
            {
                DeliveryAttempts.Add((externalChatId, text));
                outcome = Deliveries.TryDequeue(out var next) ? next : ChatDelivery.Delivered;
                gate = DeliveryGate;
            }

            if (gate is not null)
            {
                GateReached.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }

            if (outcome == ChatDelivery.Delivered)
            {
                await SendAsync(externalChatId, text, ct);
            }

            return outcome;
        }

        public List<(string ChatId, string ChannelMessageId, string Emoji)> Reactions { get; } = [];
        public List<(Guid UserId, Guid PromptId, string ChatId, bool CanStop)> Working { get; } = [];
        public List<(string ChatId, Guid PromptId, string Label)> Progress { get; } = [];

        /// <summary>
        /// Every call in order: <c>send:&lt;chat&gt;</c>, <c>stop:&lt;chat&gt;</c>, <c>work:&lt;chat&gt;</c>, <c>react:&lt;chat&gt;</c>,
        /// <c>progress:&lt;chat&gt;</c>.
        /// </summary>
        public List<string> Calls { get; } = [];

        /// <summary>When set, every courtesy call (react, working, progress, stop) throws it after being recorded.</summary>
        public Exception? CourtesyFailure { get; set; }

        private Task Courtesy() => CourtesyFailure is { } failure ? Task.FromException(failure) : Task.CompletedTask;

        public async Task<bool> ReactAsync(string externalChatId, string channelMessageId, string emoji, CancellationToken ct)
        {
            lock (Sent)
            {
                Reactions.Add((externalChatId, channelMessageId, emoji));
                Calls.Add($"react:{externalChatId}");
            }

            await Courtesy();
            return true;
        }

        public Task ShowWorkingAsync(Guid userId, Guid promptId, string externalChatId, bool canStop, CancellationToken ct)
        {
            lock (Sent)
            {
                Working.Add((userId, promptId, externalChatId, canStop));
                Calls.Add($"work:{externalChatId}");
            }

            return Courtesy();
        }

        public Task ShowProgressAsync(string externalChatId, Guid promptId, string label, CancellationToken ct)
        {
            lock (Sent)
            {
                Progress.Add((externalChatId, promptId, label));
                Calls.Add($"progress:{externalChatId}");
            }

            return Courtesy();
        }

        /// <summary>When set, each stop waits for it after being recorded (a stalled indicator).</summary>
        public TaskCompletionSource? StopGate { get; set; }

        public async Task StopWorkingAsync(string externalChatId, Guid promptId, CancellationToken ct)
        {
            lock (Sent)
            {
                Calls.Add($"stop:{externalChatId}");
            }

            if (StopGate is { } gate)
            {
                await gate.Task;
            }

            await Courtesy();
        }
    }

    public sealed class CapturingLogger : ILogger<AgentHub>
    {
        private readonly List<string> _messages = [];
        private readonly List<(LogLevel Level, string Message, bool WithException)> _entries = [];

        /// <summary>Every entry with its level and whether it carried an exception (a stack trace).</summary>
        public IReadOnlyList<(LogLevel Level, string Message, bool WithException)> Entries
        {
            get
            {
                lock (_messages)
                {
                    return [.. _entries];
                }
            }
        }

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
            {
                _messages.Add(formatter(state, exception));
                _entries.Add((logLevel, formatter(state, exception), exception is not null));
            }
        }
    }
}
