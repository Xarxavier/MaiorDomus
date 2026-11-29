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

            return Task.CompletedTask;
        }

        public async Task<ServerFrame?> ReceiveAsync(CancellationToken ct)
        {
            return await _inbound.Reader.WaitToReadAsync(ct) && _inbound.Reader.TryRead(out var frame) ? frame : null;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
