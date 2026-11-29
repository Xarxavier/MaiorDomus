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

        public Task SendAsync(AgentFrame frame, CancellationToken ct)
        {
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
