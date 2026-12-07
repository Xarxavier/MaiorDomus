using System.Text.Json;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.Extensions.DependencyInjection;
using static Maiordomus.Application.Tests.Features.Agent.AgentHubTests;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>
/// Agents announce what they can do in <c>hello</c>: one with <c>cancel</c> gets a Stop on the chat's indicator and
/// <c>cancel</c> frames; <c>progress</c> frames from the agent carrying the prompt become labels on the indicator.
/// </summary>
public class AgentHubStopAndProgressTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeChannel _channel = new();
    private readonly CapturingLogger _log = new();
    private readonly ServiceProvider _services;
    private readonly AgentHub _hub;

    public AgentHubStopAndProgressTests()
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IMaiordomusDb>(_ => _db.New());
        _services = services.BuildServiceProvider();
        _hub = new AgentHub(_services.GetRequiredService<IServiceScopeFactory>(), [_channel], _clock, _log);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<Guid> QueueAsync(Guid user, string text = "hi")
    {
        await using var scope = _services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
            new ReceiveInboundMessageRequest(user, ConversationChannels.Telegram, "100", $"100:{Guid.NewGuid()}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return result.MessageId;
    }

    private async Task<FakeSocket> ConnectAsync(Guid user, string? machine = null, string[]? capabilities = null)
    {
        var socket = new FakeSocket();
        await _hub.ConnectAsync(user, Guid.NewGuid(), machine, socket, Ct);
        if (capabilities is not null)
        {
            await FrameAsync(user, socket, new { type = "hello", agentVersion = "0.9.0", claudeVersion = "2.1", capabilities });
        }

        return socket;
    }

    private Task FrameAsync(Guid user, FakeSocket socket, object frame) =>
        _hub.HandleFrameAsync(user, socket, JsonSerializer.Serialize(frame), Ct);

    private async Task<ConversationMessage> MessageAsync(Guid id) =>
        (await _db.AllAsync<ConversationMessage>()).Single(m => m.Id == id);

    private static string[] Types(FakeSocket socket) => [.. socket.Frames.Select(f => f.GetProperty("type").GetString()!)];

    [Fact]
    public async Task An_agent_announcing_cancel_gets_a_stop_button_on_the_indicator()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel", "progress"]);
        var prompt = await QueueAsync(Ana);

        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.Equal(["prompt"], Types(socket));
        Assert.Equal([(Ana, prompt, "100", true)], _channel.Working);
    }

    [Fact]
    public async Task An_old_agent_without_capabilities_gets_no_stop_button_and_no_cancel_frame()
    {
        var socket = await ConnectAsync(Ana);
        await FrameAsync(Ana, socket, new { type = "hello", agentVersion = "0.1.0", claudeVersion = "2.1" });
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        var cancelled = await _hub.CancelPromptAsync(Ana, prompt, Ct);

        Assert.False(cancelled);
        Assert.Equal([(Ana, prompt, "100", false)], _channel.Working);
        Assert.Equal(["prompt"], Types(socket));
        Assert.Equal(ConversationMessageStatus.Delivered, (await MessageAsync(prompt)).Status);
    }

    [Fact]
    public async Task Unknown_capabilities_are_not_supported()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["Cancel", "cancel-v2", "progress"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.False(await _hub.CancelPromptAsync(Ana, prompt, Ct));
        Assert.Equal([(Ana, prompt, "100", false)], _channel.Working);
        Assert.Equal(["prompt"], Types(socket));
    }

    [Fact]
    public async Task A_prompt_sent_before_hello_gets_the_stop_button_once_hello_announces_cancel()
    {
        var prompt = await QueueAsync(Ana);
        var socket = await ConnectAsync(Ana);
        Assert.Equal([(Ana, prompt, "100", false)], _channel.Working);

        await FrameAsync(Ana, socket, new { type = "hello", agentVersion = "0.9.0", claudeVersion = "2.1", capabilities = new[] { "cancel" } });

        Assert.Equal([(Ana, prompt, "100", false), (Ana, prompt, "100", true)], _channel.Working);
        Assert.True(await _hub.CancelPromptAsync(Ana, prompt, Ct));
    }

    [Fact]
    public async Task Cancel_sends_the_cancel_frame_to_the_agent_carrying_the_prompt_and_changes_nothing_else()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        var cancelled = await _hub.CancelPromptAsync(Ana, prompt, Ct);

        Assert.True(cancelled);
        Assert.Equal(["prompt", "cancel"], Types(socket));
        var frame = socket.Frames[1];
        Assert.Equal($$"""{"type":"cancel","id":"{{prompt}}"}""", frame.GetRawText());
        Assert.Equal(ConversationMessageStatus.Delivered, (await MessageAsync(prompt)).Status);
        Assert.Empty(_channel.Sent);
        Assert.Empty(_channel.Reactions);
    }

    [Fact]
    public async Task Cancel_goes_only_to_the_carrier_among_several_machines()
    {
        var carrier = await ConnectAsync(Ana, machine: "desk", capabilities: ["cancel"]);
        var other = await ConnectAsync(Ana, machine: "laptop", capabilities: ["cancel"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        Assert.True(await _hub.CancelPromptAsync(Ana, prompt, Ct));

        Assert.Equal(["prompt", "cancel"], Types(carrier));
        Assert.Empty(other.Frames);
    }

    [Fact]
    public async Task Cancel_of_a_prompt_that_is_not_the_users_in_flight_one_sends_nothing()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel"]);
        var bobsSocket = await ConnectAsync(Bob, capabilities: ["cancel"]);
        var inFlight = await QueueAsync(Ana, "one");
        var waiting = await QueueAsync(Ana, "two");
        var bobs = await QueueAsync(Bob);
        await _hub.PromptQueuedAsync(Ana, Ct);
        await _hub.PromptQueuedAsync(Bob, Ct);

        Assert.False(await _hub.CancelPromptAsync(Ana, waiting, Ct));
        Assert.False(await _hub.CancelPromptAsync(Ana, bobs, Ct));
        Assert.False(await _hub.CancelPromptAsync(Bob, inFlight, Ct));
        Assert.False(await _hub.CancelPromptAsync(Ana, Guid.NewGuid(), Ct));

        Assert.Equal(["prompt"], Types(socket));
        Assert.Equal(["prompt"], Types(bobsSocket));
    }

    [Fact]
    public async Task Cancel_of_an_answered_prompt_sends_nothing()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, socket, new { type = "reply", id = prompt.ToString(), text = "done", sessionId = "s-1" });

        Assert.False(await _hub.CancelPromptAsync(Ana, prompt, Ct));

        Assert.Equal(["prompt"], Types(socket));
    }

    [Fact]
    public async Task The_cancelled_error_says_stopped_without_the_sad_reaction()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel"]);
        var prompt = await QueueAsync(Ana);
        var next = await QueueAsync(Ana, "two");
        await _hub.PromptQueuedAsync(Ana, Ct);

        await FrameAsync(Ana, socket, new { type = "error", id = prompt.ToString(), message = "msnAgentClaudeCancelled", tainted = false });

        Assert.Equal("⏹ Stopped. Send a new message whenever you like.", AgentHub.CancelledText);
        Assert.Equal([("100", AgentHub.CancelledText)], _channel.Sent);
        Assert.Empty(_channel.Reactions);
        Assert.Equal(["work:100", "stop:100", "send:100", "work:100"], _channel.Calls);
        Assert.Equal(ConversationMessageStatus.Failed, (await MessageAsync(prompt)).Status);
        Assert.Equal(next.ToString(), socket.Frames[1].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Other_agent_errors_keep_the_usual_text_and_reaction()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        await FrameAsync(Ana, socket, new { type = "error", id = prompt.ToString(), message = "msnAgentClaudeTimeout" });

        Assert.Equal([("100", AgentHub.AgentErrorText)], _channel.Sent);
        Assert.Equal(AgentHub.FailedReaction, Assert.Single(_channel.Reactions).Emoji);
    }

    [Fact]
    public async Task Progress_from_the_carrier_shows_the_label_of_the_tool()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["cancel", "progress"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        await FrameAsync(Ana, socket, new { type = "progress", id = prompt.ToString(), tool = "mcp__maiordomus__finance_list_accounts" });
        await FrameAsync(Ana, socket, new { type = "progress", id = prompt.ToString(), tool = "WebSearch" });

        Assert.Equal([("100", prompt, AgentProgressLabels.Finance), ("100", prompt, AgentProgressLabels.Other)], _channel.Progress);
        Assert.Equal(["work:100", "progress:100", "progress:100"], _channel.Calls);
        Assert.Equal(["prompt"], Types(socket));
        Assert.Equal(ConversationMessageStatus.Delivered, (await MessageAsync(prompt)).Status);
    }

    [Fact]
    public async Task Progress_is_accepted_from_an_agent_that_did_not_announce_it()
    {
        // Capabilities only gate what the server sends; a frame from the carrier is valid either way.
        var socket = await ConnectAsync(Ana);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        await FrameAsync(Ana, socket, new { type = "progress", id = prompt.ToString(), tool = "mem_search" });

        Assert.Equal([("100", prompt, AgentProgressLabels.Memory)], _channel.Progress);
    }

    [Fact]
    public async Task Progress_from_another_connection_or_for_another_prompt_is_ignored()
    {
        var carrier = await ConnectAsync(Ana, machine: "desk", capabilities: ["progress"]);
        var other = await ConnectAsync(Ana, machine: "laptop", capabilities: ["progress"]);
        var bobsSocket = await ConnectAsync(Bob, capabilities: ["progress"]);
        var prompt = await QueueAsync(Ana, "one");
        var waiting = await QueueAsync(Ana, "two");
        await _hub.PromptQueuedAsync(Ana, Ct);

        await FrameAsync(Ana, other, new { type = "progress", id = prompt.ToString(), tool = "mem_search" });
        await FrameAsync(Ana, carrier, new { type = "progress", id = waiting.ToString(), tool = "mem_search" });
        await FrameAsync(Ana, carrier, new { type = "progress", id = Guid.NewGuid().ToString(), tool = "mem_search" });
        await FrameAsync(Bob, bobsSocket, new { type = "progress", id = prompt.ToString(), tool = "mem_search" });

        Assert.Empty(_channel.Progress);
        Assert.Equal(["work:100"], _channel.Calls);
    }

    [Fact]
    public async Task Progress_after_the_reply_is_ignored()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["progress"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, socket, new { type = "reply", id = prompt.ToString(), text = "done", sessionId = "s-1" });

        await FrameAsync(Ana, socket, new { type = "progress", id = prompt.ToString(), tool = "mem_search" });

        Assert.Empty(_channel.Progress);
    }

    [Fact]
    public async Task Progress_with_an_invalid_tool_name_is_dropped()
    {
        var socket = await ConnectAsync(Ana, capabilities: ["progress"]);
        var prompt = await QueueAsync(Ana);
        await _hub.PromptQueuedAsync(Ana, Ct);

        await FrameAsync(Ana, socket, new { type = "progress", id = prompt.ToString(), tool = "rm -rf /" });
        await FrameAsync(Ana, socket, new { type = "progress", id = prompt.ToString(), tool = new string('a', 129) });

        Assert.Empty(_channel.Progress);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failing_courtesy_calls_never_stop_a_prompt_its_reply_or_an_error_notice(bool timeout)
    {
        // An HTTP timeout surfaces as a cancellation while the hub's token is not cancelled.
        _channel.CourtesyFailure = timeout
            ? new TaskCanceledException("timed out", new TimeoutException())
            : new HttpRequestException("connection reset");
        var socket = await ConnectAsync(Ana, capabilities: ["cancel", "progress"]);
        var first = await QueueAsync(Ana, "one");
        var second = await QueueAsync(Ana, "two");

        await _hub.PromptQueuedAsync(Ana, Ct);
        await FrameAsync(Ana, socket, new { type = "progress", id = first.ToString(), tool = "mem_search" });
        await FrameAsync(Ana, socket, new { type = "reply", id = first.ToString(), text = "done", sessionId = "s-1" });
        await FrameAsync(Ana, socket, new { type = "error", id = second.ToString(), message = "msnAgentClaudeTimeout" });

        Assert.Equal(["prompt", "prompt"], Types(socket));
        Assert.Equal([("100", "done"), ("100", AgentHub.AgentErrorText)], _channel.Sent);
        Assert.Equal(["work:100", "progress:100", "stop:100", "send:100", "work:100", "stop:100", "send:100", "react:100"], _channel.Calls);
        Assert.Equal(ConversationMessageStatus.Answered, (await MessageAsync(first)).Status);
        Assert.Equal(ConversationMessageStatus.Failed, (await MessageAsync(second)).Status);
    }

    [Fact]
    public void Hello_capabilities_are_parsed_defensively()
    {
        var hello = Assert.IsType<AgentHelloFrame>(AgentProtocol.Parse(
            """{"type":"hello","agentVersion":"1","capabilities":["cancel",7,null,"progress","x","cancel"]}"""));
        Assert.Equal(["cancel", "progress"], hello.Capabilities);

        var old = Assert.IsType<AgentHelloFrame>(AgentProtocol.Parse("""{"type":"hello","agentVersion":"0.1.0","claudeVersion":"2.1"}"""));
        Assert.Equal("0.1.0", old.AgentVersion);
        Assert.Empty(old.Capabilities);

        var notAnArray = Assert.IsType<AgentHelloFrame>(AgentProtocol.Parse("""{"type":"hello","capabilities":"cancel"}"""));
        Assert.Empty(notAnArray.Capabilities);

        var many = string.Join(",", Enumerable.Repeat("\"junk\"", 1000)) + ",\"cancel\"";
        var flooded = Assert.IsType<AgentHelloFrame>(AgentProtocol.Parse($$"""{"type":"hello","capabilities":[{{many}}]}"""));
        Assert.Empty(flooded.Capabilities);
    }

    [Theory]
    [InlineData("mcp__maiordomus__finance_list", true)]
    [InlineData("Bash", true)]
    [InlineData("a.b:c-d_e", true)]
    [InlineData("", false)]
    [InlineData("two words", false)]
    [InlineData("tool\n", false)]
    [InlineData("herramienta_ñ", false)]
    public void Progress_frames_accept_only_plain_tool_names(string tool, bool accepted)
    {
        var id = Guid.NewGuid();
        var frame = AgentProtocol.Parse(JsonSerializer.Serialize(new { type = "progress", id = id.ToString(), tool }));

        if (accepted)
        {
            Assert.Equal(new AgentProgressFrame(id, tool), frame);
        }
        else
        {
            Assert.Null(frame);
        }
    }

    [Fact]
    public void Progress_tool_names_are_at_most_128_characters()
    {
        var id = Guid.NewGuid().ToString();
        Assert.NotNull(AgentProtocol.Parse(JsonSerializer.Serialize(new { type = "progress", id, tool = new string('a', 128) })));
        Assert.Null(AgentProtocol.Parse(JsonSerializer.Serialize(new { type = "progress", id, tool = new string('a', 129) })));
        Assert.Null(AgentProtocol.Parse(JsonSerializer.Serialize(new { type = "progress", id = "not-a-guid", tool = "Bash" })));
        Assert.Null(AgentProtocol.Parse(JsonSerializer.Serialize(new { type = "progress", id, tool = 5 })));
    }

    [Fact]
    public void The_cancel_frame_carries_only_type_and_id()
    {
        var id = Guid.NewGuid();
        Assert.Equal($$"""{"type":"cancel","id":"{{id}}"}""", AgentProtocol.Cancel(id));
    }
}
