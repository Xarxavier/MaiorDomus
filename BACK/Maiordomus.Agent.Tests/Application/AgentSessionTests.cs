using System.Threading.Channels;
using Maiordomus.Agent.Application;
using Maiordomus.Agent.Protocol;
using Maiordomus.Agent.Tests.Support;

namespace Maiordomus.Agent.Tests.Application;

public class AgentSessionTests
{
    [Fact]
    public async Task Sends_hello_first_answers_ping_and_processes_prompts_in_order()
    {
        var runner = new FakeClaudeRunner()
            .Returns(ClaudeRunResult.Success("one", "s-1"))
            .Returns(ClaudeRunResult.Success("two", "s-1"));
        var connection = new ScriptedConnection(
            keepOpen: false,
            new PingFrame(),
            new PromptFrame("p-1", "c-1", "first", null),
            new PromptFrame("p-2", "c-1", "second", "s-1"));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        await session.RunAsync(connection, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None);

        Assert.Equal(
            [
                new HelloFrame("0.1.0", "2.1.0"),
                new PongFrame(),
                new ReplyFrame("p-1", "one", "s-1"),
                new ReplyFrame("p-2", "two", "s-1"),
            ],
            connection.Sent);
        Assert.Equal(["first", "second"], runner.Requests.Select(r => r.Prompt));
    }

    [Fact]
    public async Task A_prompt_requeued_for_a_missing_session_runs_again_when_the_server_resends_it_at_once()
    {
        var runner = new FakeClaudeRunner()
            .Returns(ClaudeRunResult.SessionNotFound("missing"))
            .Returns(ClaudeRunResult.Success("fresh answer", "s-new"));
        var connection = new ScriptedConnection(keepOpen: true, new PromptFrame("p-1", "c-1", "hi", "s-gone", RequeueOnMissingSession: true))
        {
            // The server requeues on the error and sends the same prompt again, fresh with context, before the agent moves on.
            Answer = frame => frame is ErrorFrame { Message: ErrorFrame.ClaudeSessionNotFound }
                ? new PromptFrame("p-1", "c-1", "hi", null, Context: "<maiordomus_context>ctx</maiordomus_context>")
                : null,
        };
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        var running = session.RunAsync(connection, new HelloFrame("0.7.0", "2"), CancellationToken.None);
        await connection.WaitForSentAsync(f => f is ReplyFrame);
        connection.Close();
        await running;

        Assert.Equal(2, runner.Requests.Count);
        Assert.Null(runner.Requests[1].ResumeSessionId);
        Assert.StartsWith("<maiordomus_context>ctx", runner.Requests[1].Prompt);
        Assert.Equal(
            [new HelloFrame("0.7.0", "2"), new ErrorFrame("p-1", ErrorFrame.ClaudeSessionNotFound), new ReplyFrame("p-1", "fresh answer", "s-new")],
            connection.Sent);
    }

    [Fact]
    public async Task Clone_commands_go_to_the_workspace_and_get_a_result_without_one()
    {
        var clone = new WorkspaceCommandFrame("w-1", WorkspaceCommandKind.Clone, "https://github.com/acme/rocket");
        var withWorkspace = new ScriptedConnection(keepOpen: false, clone);
        var withoutWorkspace = new ScriptedConnection(keepOpen: false, clone);
        var workspace = new RecordingWorkspace();
        var processor = new PromptProcessor(new FakeClaudeRunner(), TimeProvider.System, TimeSpan.FromMinutes(1));

        await new AgentSession(processor, workspace: workspace).RunAsync(withWorkspace, new HelloFrame("0.3.0", "2"), CancellationToken.None);
        await new AgentSession(processor).RunAsync(withoutWorkspace, new HelloFrame("0.3.0", "2"), CancellationToken.None);

        Assert.Equal([clone], workspace.Handled);
        Assert.Equal(new BridgeResultFrame("w-1", false, "internal"), withoutWorkspace.Sent[1]);
    }

    private sealed class RecordingWorkspace : IWorkspaceCommands
    {
        public List<WorkspaceCommandFrame> Handled { get; } = [];

        public Task HandleAsync(WorkspaceCommandFrame command, IAgentConnection server, CancellationToken ct)
        {
            Handled.Add(command);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Ping_is_answered_while_a_prompt_is_still_running()
    {
        var release = new TaskCompletionSource<ClaudeRunResult>();
        var runner = new FakeClaudeRunner().Runs((_, _) => release.Task);
        var connection = new ScriptedConnection(keepOpen: true, new PromptFrame("p-1", "c-1", "slow", null), new PingFrame());
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        var running = session.RunAsync(connection, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None);
        await connection.WaitForSentAsync(f => f is PongFrame);
        release.SetResult(ClaudeRunResult.Success("done", "s-1"));
        await connection.WaitForSentAsync(f => f is ReplyFrame);
        connection.Close();
        await running;

        Assert.Equal(new PongFrame(), connection.Sent[1]);
        Assert.Equal(new ReplyFrame("p-1", "done", "s-1"), connection.Sent[2]);
    }

    [Fact]
    public async Task Reset_frame_is_applied_before_later_prompts()
    {
        var runner = new FakeClaudeRunner();
        var connection = new ScriptedConnection(
            keepOpen: false,
            new ResetFrame("c-1"),
            new PromptFrame("p-1", "c-1", "fresh", "s-stale"));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        await session.RunAsync(connection, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None);

        Assert.Null(Assert.Single(runner.Requests).ResumeSessionId);
    }

    [Fact]
    public async Task A_prompt_id_already_answered_or_queued_is_not_run_again()
    {
        var runner = new FakeClaudeRunner()
            .Returns(ClaudeRunResult.Success("one", "s-1"))
            .Returns(ClaudeRunResult.Success("two", "s-1"));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));
        var first = new ScriptedConnection(
            keepOpen: false,
            new PromptFrame("p-1", "c-1", "first", null),
            new PromptFrame("p-1", "c-1", "first", null));
        await session.RunAsync(first, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None);

        // The next connection gets the same id again, then a new prompt.
        var second = new ScriptedConnection(
            keepOpen: false,
            new PromptFrame("p-1", "c-1", "first", null),
            new PromptFrame("p-2", "c-1", "second", "s-1"));
        await session.RunAsync(second, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None);

        Assert.Equal(["first", "second"], runner.Requests.Select(r => r.Prompt));
        Assert.Equal([new ReplyFrame("p-1", "one", "s-1")], first.Sent.OfType<ReplyFrame>());
        Assert.Equal([new ReplyFrame("p-2", "two", "s-1")], second.Sent.OfType<ReplyFrame>());
    }

    [Fact]
    public async Task A_prompt_whose_reply_could_not_be_sent_runs_again_when_resent()
    {
        var runner = new FakeClaudeRunner()
            .Returns(ClaudeRunResult.Success("lost", "s-1"))
            .Returns(ClaudeRunResult.Success("again", "s-1"));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));
        var broken = new ScriptedConnection(keepOpen: false, new PromptFrame("p-1", "c-1", "hi", null)) { FailReplies = true };
        await Assert.ThrowsAnyAsync<IOException>(() => session.RunAsync(broken, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None));

        var next = new ScriptedConnection(keepOpen: false, new PromptFrame("p-1", "c-1", "hi", null));
        await session.RunAsync(next, new HelloFrame("0.1.0", "2.1.0"), CancellationToken.None);

        Assert.Equal([new ReplyFrame("p-1", "again", "s-1")], next.Sent.OfType<ReplyFrame>());
    }

    [Fact]
    public async Task Cancel_stops_the_running_turn_answers_it_once_and_the_session_carries_on()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeClaudeRunner()
            .Runs(async (_, ct) =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return ClaudeRunResult.Success("never", "s-1");
            })
            .Returns(ClaudeRunResult.Success("next", "s-1"));
        var connection = new ScriptedConnection(keepOpen: true, new PromptFrame("p-1", "c-1", "long task", "s-1"));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        var running = session.RunAsync(connection, new HelloFrame("0.5.0", "2"), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        connection.Push(new CancelFrame("p-1"));
        await connection.WaitForSentAsync(f => f is ErrorFrame);
        // A second cancel, the same prompt again and a new prompt of the same conversation.
        connection.Push(new CancelFrame("p-1"));
        connection.Push(new PromptFrame("p-1", "c-1", "long task", "s-1"));
        connection.Push(new PromptFrame("p-2", "c-1", "and now?", "s-1"));
        connection.Push(new PingFrame());
        await connection.WaitForSentAsync(f => f is ReplyFrame);
        connection.Close();
        var end = await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(SessionEnd.Closed, end);
        // The pong may overtake the reply (pings never wait for a turn); everything else is in order and sent once.
        Assert.Equal(
            [new HelloFrame("0.5.0", "2"), new ErrorFrame("p-1", "msnAgentClaudeCancelled"), new ReplyFrame("p-2", "next", "s-1")],
            connection.Sent.Where(f => f is not PongFrame));
        Assert.Single(connection.Sent, f => f is PongFrame);
        Assert.Equal(["long task", "and now?"], runner.Requests.Select(r => r.Prompt));
        // The cancelled turn did not reset the conversation: the next prompt resumes the same session.
        Assert.Equal("s-1", runner.Requests[1].ResumeSessionId);
    }

    [Fact]
    public async Task Cancel_drops_a_queued_prompt_at_once_and_it_never_runs()
    {
        var release = new TaskCompletionSource<ClaudeRunResult>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeClaudeRunner().Runs((_, _) =>
        {
            started.SetResult();
            return release.Task;
        });
        var connection = new ScriptedConnection(
            keepOpen: true,
            new PromptFrame("p-1", "c-1", "first", null),
            new PromptFrame("p-2", "c-1", "second", null, SessionTainted: true));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        var running = session.RunAsync(connection, new HelloFrame("0.5.0", "2"), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        connection.Push(new CancelFrame("p-2"));
        // Answered while the first prompt is still running.
        await connection.WaitForSentAsync(f => f is ErrorFrame);
        connection.Push(new PromptFrame("p-2", "c-1", "second", null));
        release.SetResult(ClaudeRunResult.Success("one", "s-1"));
        await connection.WaitForSentAsync(f => f is ReplyFrame);
        connection.Close();
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(
            [new HelloFrame("0.5.0", "2"), new ErrorFrame("p-2", "msnAgentClaudeCancelled"), new ReplyFrame("p-1", "one", "s-1")],
            connection.Sent);
        Assert.Equal(["first"], runner.Requests.Select(r => r.Prompt));
    }

    [Fact]
    public async Task Cancel_of_an_unknown_or_already_answered_prompt_is_ignored()
    {
        var runner = new FakeClaudeRunner().Returns(ClaudeRunResult.Success("one", "s-1"));
        var connection = new ScriptedConnection(keepOpen: true, new CancelFrame("p-unknown"), new PromptFrame("p-1", "c-1", "first", null));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)));

        var running = session.RunAsync(connection, new HelloFrame("0.5.0", "2"), CancellationToken.None);
        await connection.WaitForSentAsync(f => f is ReplyFrame);
        connection.Push(new CancelFrame("p-1"));
        connection.Push(new PingFrame());
        await connection.WaitForSentAsync(f => f is PongFrame);
        connection.Close();
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal([new HelloFrame("0.5.0", "2"), new ReplyFrame("p-1", "one", "s-1"), new PongFrame()], connection.Sent);
    }

    private sealed class RecordingSwitch : IWorkSwitch
    {
        public List<bool> Applied { get; } = [];

        public Task SetEnabledAsync(bool enabled, CancellationToken ct)
        {
            lock (Applied)
            {
                Applied.Add(enabled);
            }

            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Work_switch_frames_turn_the_terminal_bridges_on_and_off_in_order()
    {
        var work = new RecordingSwitch();
        var connection = new ScriptedConnection(keepOpen: false, new WorkStateFrame(true), new WorkStateFrame(false), new PingFrame(), new WorkStateFrame(true));
        var session = new AgentSession(new PromptProcessor(new FakeClaudeRunner(), TimeProvider.System, TimeSpan.FromMinutes(1)), workSwitch: work);

        var end = await session.RunAsync(connection, new HelloFrame("0.4.0", "2"), CancellationToken.None);

        Assert.Equal(SessionEnd.Closed, end);
        Assert.Equal([true, false, true], work.Applied);
        Assert.Equal([new HelloFrame("0.4.0", "2"), new PongFrame()], connection.Sent);
    }

    [Fact]
    public async Task Sleep_stops_the_running_claude_turn_and_the_bridges_and_ends_the_session_asleep()
    {
        var started = new TaskCompletionSource();
        var cancelled = false;
        var runner = new FakeClaudeRunner().Runs(async (_, ct) =>
        {
            started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                throw;
            }

            return ClaudeRunResult.Success("never", "s-1");
        });
        var work = new RecordingSwitch();
        var connection = new ScriptedConnection(keepOpen: true, new PromptFrame("p-1", "c-1", "long task", null));
        var session = new AgentSession(new PromptProcessor(runner, TimeProvider.System, TimeSpan.FromMinutes(1)), workSwitch: work);

        var running = session.RunAsync(connection, new HelloFrame("0.4.0", "2"), CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        connection.Push(new SleepFrame());
        var end = await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(SessionEnd.Asleep, end);
        Assert.True(cancelled);
        Assert.Equal([false], work.Applied);
        Assert.DoesNotContain(connection.Sent, f => f is ReplyFrame or ErrorFrame);
    }

    [Fact]
    public async Task Sleep_still_ends_the_session_asleep_when_stopping_the_bridges_fails()
    {
        var logged = new List<string>();
        var connection = new ScriptedConnection(keepOpen: true, new SleepFrame());
        var session = new AgentSession(
            new PromptProcessor(new FakeClaudeRunner(), TimeProvider.System, TimeSpan.FromMinutes(1)),
            workSwitch: new FailingSwitch(),
            log: logged.Add);

        var end = await session.RunAsync(connection, new HelloFrame("0.4.0", "2"), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(SessionEnd.Asleep, end);
        Assert.Contains(logged, l => l.Contains("Stopping the terminal bridges for sleep failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sleep_waits_for_a_pending_terminal_command_so_nothing_answers_after_the_session_ended()
    {
        var bridge = new SlowBridge();
        var connection = new ScriptedConnection(keepOpen: true, new BridgeCommandFrame("c-1", BridgeCommandKind.SendText, "1-1", "hi", null));
        var session = new AgentSession(new PromptProcessor(new FakeClaudeRunner(), TimeProvider.System, TimeSpan.FromMinutes(1)), bridge);

        var running = session.RunAsync(connection, new HelloFrame("0.4.0", "2"), CancellationToken.None);
        await bridge.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        connection.Push(new SleepFrame());
        var end = await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var sentWhenEnded = connection.Sent.Count;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(SessionEnd.Asleep, end);
        Assert.True(bridge.Finished);
        Assert.Equal(sentWhenEnded, connection.Sent.Count);
    }

    [Fact]
    public async Task Sleep_gives_up_on_work_that_ignores_cancellation_after_the_drain_timeout()
    {
        var never = new TaskCompletionSource();
        var bridge = new SlowBridge { IgnoreCancellation = never.Task };
        var connection = new ScriptedConnection(keepOpen: true, new BridgeCommandFrame("c-1", BridgeCommandKind.Clear, "1-1", null, null));
        var session = new AgentSession(
            new PromptProcessor(new FakeClaudeRunner(), TimeProvider.System, TimeSpan.FromMinutes(1)), bridge, drainTimeout: TimeSpan.FromMilliseconds(100));

        var running = session.RunAsync(connection, new HelloFrame("0.4.0", "2"), CancellationToken.None);
        await bridge.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        connection.Push(new SleepFrame());

        Assert.Equal(SessionEnd.Asleep, await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        never.SetResult();
    }

    private sealed class FailingSwitch : IWorkSwitch
    {
        public Task SetEnabledAsync(bool enabled, CancellationToken ct) => throw new IOException("bridge stuck");
    }

    /// <summary>A terminal command that runs until cancelled (or until <see cref="IgnoreCancellation"/> completes).</summary>
    private sealed class SlowBridge : IBridgeCommands
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? IgnoreCancellation { get; init; }
        public bool Finished { get; private set; }

        public Task AttachAsync(IAgentConnection server, CancellationToken ct) => Task.CompletedTask;

        public void Detach(IAgentConnection server)
        {
        }

        public async Task HandleAsync(BridgeCommandFrame command, IAgentConnection server, CancellationToken ct)
        {
            Started.TrySetResult();
            try
            {
                if (IgnoreCancellation is { } ignore)
                {
                    await ignore;
                }
                else
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }

                await server.SendAsync(new BridgeResultFrame(command.Id, true, null), ct);
            }
            finally
            {
                Finished = true;
            }
        }
    }

    private sealed class ScriptedConnection : IAgentDuplexConnection
    {
        private readonly Channel<ServerFrame> _inbound = Channel.CreateUnbounded<ServerFrame>();

        public ScriptedConnection(bool keepOpen, params ServerFrame[] frames)
        {
            foreach (var frame in frames)
            {
                _inbound.Writer.TryWrite(frame);
            }

            if (!keepOpen)
            {
                Close();
            }
        }

        public List<AgentFrame> Sent { get; } = [];

        public void Close() => _inbound.Writer.TryComplete();

        public void Push(ServerFrame frame) => _inbound.Writer.TryWrite(frame);

        public async Task WaitForSentAsync(Func<AgentFrame, bool> predicate)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (Sent)
                {
                    if (Sent.Any(predicate))
                    {
                        return;
                    }
                }

                await Task.Delay(10);
            }

            throw new TimeoutException("Expected frame was not sent.");
        }

        /// <summary>Replies fail to send, as on a socket that broke after the prompt arrived.</summary>
        public bool FailReplies { get; init; }

        public Task SendAsync(AgentFrame frame, CancellationToken ct)
        {
            if (FailReplies && frame is ReplyFrame or ErrorFrame)
            {
                throw new IOException("The socket is gone.");
            }

            lock (Sent)
            {
                Sent.Add(frame);
            }

            // A server that answers a frame at once, before the agent has done anything else.
            if (Answer?.Invoke(frame) is { } answer)
            {
                Push(answer);
            }

            return Task.CompletedTask;
        }

        public Func<AgentFrame, ServerFrame?>? Answer { get; init; }

        public async Task<ServerFrame?> ReceiveAsync(CancellationToken ct)
        {
            return await _inbound.Reader.WaitToReadAsync(ct) && _inbound.Reader.TryRead(out var frame) ? frame : null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
