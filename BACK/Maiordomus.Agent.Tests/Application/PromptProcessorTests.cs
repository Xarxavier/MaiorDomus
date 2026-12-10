using Maiordomus.Agent.Application;
using Maiordomus.Agent.Protocol;
using Maiordomus.Agent.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Application;

public class PromptProcessorTests
{
    private readonly FakeClaudeRunner _runner = new();
    private readonly FakeAgentConnection _connection = new();
    private readonly FakeTimeProvider _time = new();

    private PromptProcessor CreateProcessor(TimeSpan? timeout = null) =>
        new(_runner, _time, timeout ?? TimeSpan.FromMinutes(10));

    [Fact]
    public async Task Prompt_without_session_starts_a_new_session_and_replies_with_the_new_session()
    {
        _runner.Returns(ClaudeRunResult.Success("answer", "s-new"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal("hello", request.Prompt);
        Assert.Null(request.ResumeSessionId);
        Assert.Equal([new ReplyFrame("p-1", "answer", "s-new")], _connection.Sent);
    }

    [Fact]
    public async Task The_servers_taint_flag_reaches_the_runner_and_the_runs_taint_reaches_the_server()
    {
        _runner.Returns(ClaudeRunResult.Success("defanged", "s-1") with { Tainted = true });
        _runner.Returns(ClaudeRunResult.Failure("boom") with { Tainted = true });

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-1", SessionTainted: true), _connection, CancellationToken.None);
        await CreateProcessor().ProcessAsync(new PromptFrame("p-2", "c-1", "again", "s-1"), _connection, CancellationToken.None);

        Assert.True(_runner.Requests[0].SessionTainted);
        Assert.False(_runner.Requests[1].SessionTainted);
        Assert.Equal([new ReplyFrame("p-1", "defanged", "s-1", Tainted: true), new ErrorFrame("p-2", ErrorFrame.ClaudeFailed, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task After_a_reset_the_old_sessions_taint_flag_is_ignored()
    {
        _runner.Returns(ClaudeRunResult.Success("fresh", "s-new"));
        var processor = CreateProcessor();
        processor.Reset(new ResetFrame("c-1"));

        await processor.ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-old", SessionTainted: true), _connection, CancellationToken.None);

        var request = Assert.Single(_runner.Requests);
        Assert.Null(request.ResumeSessionId);
        Assert.False(request.SessionTainted);
    }

    [Fact]
    public async Task Claude_output_over_the_limit_is_answered_with_a_stable_code_and_no_text()
    {
        _runner.Returns(ClaudeRunResult.OutputTooLarge("stdout passed 256 KiB"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);

        Assert.Equal([new ErrorFrame("p-1", "msnAgentClaudeOutputTooLarge")], _connection.Sent);
    }

    [Fact]
    public async Task Prompt_with_session_resumes_it()
    {
        _runner.Returns(ClaudeRunResult.Success("answer", "s-1"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-1"), _connection, CancellationToken.None);

        Assert.Equal("s-1", Assert.Single(_runner.Requests).ResumeSessionId);
        Assert.Equal([new ReplyFrame("p-1", "answer", "s-1")], _connection.Sent);
    }

    [Fact]
    public async Task Claude_failure_is_reported_as_claude_failed_error()
    {
        _runner.Returns(ClaudeRunResult.Failure("is_error"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);

        Assert.Equal([new ErrorFrame("p-1", "msnAgentClaudeFailed")], _connection.Sent);
    }

    [Fact]
    public async Task Runner_exception_is_reported_as_claude_failed_error()
    {
        _runner.Runs((_, _) => throw new InvalidOperationException("boom"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);

        Assert.Equal([new ErrorFrame("p-1", "msnAgentClaudeFailed")], _connection.Sent);
    }

    [Fact]
    public async Task Timeout_cancels_the_run_and_is_reported_as_claude_timeout_error()
    {
        var started = new TaskCompletionSource();
        _runner.Runs(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return ClaudeRunResult.Success("never", "s");
        });

        var processing = CreateProcessor(TimeSpan.FromMinutes(10))
            .ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);
        await started.Task;
        _time.Advance(TimeSpan.FromMinutes(10));
        await processing;

        Assert.Equal([new ErrorFrame("p-1", "msnAgentClaudeTimeout")], _connection.Sent);
    }

    [Fact]
    public async Task Shutdown_cancellation_propagates_without_sending_an_error()
    {
        using var shutdown = new CancellationTokenSource();
        _runner.Runs(async (_, ct) =>
        {
            await shutdown.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return ClaudeRunResult.Success("never", "s");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateProcessor()
            .ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, shutdown.Token));

        Assert.Empty(_connection.Sent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_cancelled_turn_stops_the_run_and_is_reported_once_with_its_taint(bool runTainted, bool sessionTainted)
    {
        using var stop = new CancellationTokenSource();
        var runCancelled = false;
        _runner.Runs(async (request, ct) =>
        {
            if (runTainted)
            {
                request.Observer!.ReportTainted();
            }

            await stop.CancelAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                runCancelled = true;
                throw;
            }

            return ClaudeRunResult.Success("never", "s");
        });

        await CreateProcessor().ProcessAsync(
            new PromptFrame("p-1", "c-1", "hello", "s-1", SessionTainted: sessionTainted), _connection, CancellationToken.None, stop.Token);

        Assert.True(runCancelled);
        Assert.Equal([new ErrorFrame("p-1", "msnAgentClaudeCancelled", runTainted || sessionTainted)], _connection.Sent);
    }

    [Fact]
    public async Task A_turn_that_finished_before_the_cancel_landed_is_answered_normally()
    {
        using var stop = new CancellationTokenSource();
        _runner.Runs(async (_, _) =>
        {
            await stop.CancelAsync();
            return ClaudeRunResult.Success("done", "s-1");
        });

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None, stop.Token);

        Assert.Equal([new ReplyFrame("p-1", "done", "s-1")], _connection.Sent);
    }

    [Fact]
    public async Task Tool_uses_are_relayed_as_progress_before_the_reply_with_only_valid_names()
    {
        ClaudeRunObserver? observer = null;
        _runner.Runs((request, _) =>
        {
            observer = request.Observer!;
            observer.ReportToolUse("mcp__maiordomus__mem_search");
            observer.ReportToolUse("not a tool name");
            observer.ReportToolUse(new string('x', 129));
            observer.ReportToolUse("ToolSearch");
            return Task.FromResult(ClaudeRunResult.Success("answer", "s-1"));
        });

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);
        // A tool use reported after the turn was answered is never relayed.
        observer!.ReportToolUse("mem_save");

        Assert.Equal(
            [
                new ProgressFrame("p-1", "mcp__maiordomus__mem_search"),
                new ProgressFrame("p-1", "ToolSearch"),
                new ReplyFrame("p-1", "answer", "s-1"),
            ],
            _connection.Sent);
    }

    [Fact]
    public async Task A_progress_frame_that_cannot_be_sent_does_not_lose_the_reply()
    {
        var connection = new FlakyProgressConnection();
        _runner.Runs((request, _) =>
        {
            request.Observer!.ReportToolUse("mem_search");
            return Task.FromResult(ClaudeRunResult.Success("answer", "s-1"));
        });

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), connection, CancellationToken.None);

        Assert.Equal([new ReplyFrame("p-1", "answer", "s-1")], connection.Sent);
    }

    private sealed class FlakyProgressConnection : IAgentConnection
    {
        public List<AgentFrame> Sent { get; } = [];

        public Task SendAsync(AgentFrame frame, CancellationToken ct)
        {
            if (frame is ProgressFrame)
            {
                throw new IOException("progress lost");
            }

            Sent.Add(frame);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_resumed_session_missing_on_this_machine_is_retried_once_as_a_new_session()
    {
        var log = new List<string>();
        _runner.Returns(ClaudeRunResult.SessionNotFound("No conversation found with session ID: s-gone"));
        _runner.Returns(ClaudeRunResult.Success("fresh answer", "s-new"));

        await new PromptProcessor(_runner, _time, TimeSpan.FromMinutes(10), log.Add)
            .ProcessAsync(new PromptFrame("p-1", "c-1", "secret text", "s-gone"), _connection, CancellationToken.None);

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal("s-gone", _runner.Requests[0].ResumeSessionId);
        Assert.Null(_runner.Requests[1].ResumeSessionId);
        Assert.Equal("secret text", _runner.Requests[1].Prompt);
        Assert.Equal([new ReplyFrame("p-1", "fresh answer", "s-new")], _connection.Sent);
        var line = Assert.Single(log);
        Assert.Equal("Session s-gone not found on this machine; starting a new one for prompt p-1.", line);
        Assert.DoesNotContain("secret text", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_new_session_after_a_missing_tainted_one_starts_clean()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing") with { Tainted = true });
        _runner.Returns(ClaudeRunResult.Success("fresh answer", "s-new"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-gone", SessionTainted: true), _connection, CancellationToken.None);

        Assert.True(_runner.Requests[0].SessionTainted);
        Assert.False(_runner.Requests[1].SessionTainted);
        Assert.Equal([new ReplyFrame("p-1", "fresh answer", "s-new", Tainted: false)], _connection.Sent);
    }

    [Fact]
    public async Task A_new_session_that_also_fails_is_reported_without_another_retry()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing"));
        _runner.Returns(ClaudeRunResult.SessionNotFound("still missing"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-gone"), _connection, CancellationToken.None);

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeFailed)], _connection.Sent);
    }

    [Fact]
    public async Task A_failed_retry_after_a_missing_tainted_session_keeps_the_taint()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing") with { Tainted = true });
        _runner.Returns(ClaudeRunResult.Failure("API Error: 529 Overloaded"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-gone", SessionTainted: true), _connection, CancellationToken.None);

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeFailed, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task A_retry_after_a_missing_tainted_session_stopped_by_the_user_keeps_the_taint()
    {
        using var stop = new CancellationTokenSource();
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing") with { Tainted = true });
        _runner.Runs(async (_, ct) =>
        {
            await stop.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return ClaudeRunResult.Success("never", "s");
        });

        await CreateProcessor().ProcessAsync(
            new PromptFrame("p-1", "c-1", "hello", "s-gone", SessionTainted: true), _connection, CancellationToken.None, stop.Token);

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeCancelled, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task A_missing_session_stopped_by_the_user_is_not_retried_and_keeps_the_taint()
    {
        using var stop = new CancellationTokenSource();
        _runner.Runs(async (_, _) =>
        {
            await stop.CancelAsync();
            return ClaudeRunResult.SessionNotFound("missing");
        });

        await CreateProcessor().ProcessAsync(
            new PromptFrame("p-1", "c-1", "hello", "s-gone", SessionTainted: true), _connection, CancellationToken.None, stop.Token);

        Assert.Single(_runner.Requests);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeCancelled, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task A_retry_after_a_missing_tainted_session_that_times_out_keeps_the_taint()
    {
        var retryStarted = new TaskCompletionSource();
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing") with { Tainted = true });
        _runner.Runs(async (_, ct) =>
        {
            retryStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return ClaudeRunResult.Success("never", "s");
        });

        var processing = CreateProcessor(TimeSpan.FromMinutes(10))
            .ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-gone", SessionTainted: true), _connection, CancellationToken.None);
        await retryStarted.Task;
        _time.Advance(TimeSpan.FromMinutes(10));
        await processing;

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeTimeout, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task Session_not_found_without_a_resumed_session_is_not_retried()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", null), _connection, CancellationToken.None);

        Assert.Single(_runner.Requests);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeFailed)], _connection.Sent);
    }

    [Fact]
    public async Task Other_failures_of_a_resumed_session_are_not_retried()
    {
        _runner.Returns(ClaudeRunResult.Failure("API Error: 529 Overloaded"));

        await CreateProcessor().ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-1"), _connection, CancellationToken.None);

        Assert.Single(_runner.Requests);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeFailed)], _connection.Sent);
    }

    [Fact]
    public async Task The_retry_shares_the_turns_timeout()
    {
        var retryStarted = new TaskCompletionSource();
        _runner.Runs((_, _) =>
        {
            _time.Advance(TimeSpan.FromMinutes(6));
            return Task.FromResult(ClaudeRunResult.SessionNotFound("missing"));
        });
        _runner.Runs(async (_, ct) =>
        {
            retryStarted.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return ClaudeRunResult.Success("never", "s");
        });

        var processing = CreateProcessor(TimeSpan.FromMinutes(10))
            .ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-gone"), _connection, CancellationToken.None);
        await retryStarted.Task;
        // Ten minutes after the turn started, not after the retry started.
        _time.Advance(TimeSpan.FromMinutes(4));
        await processing;

        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeTimeout)], _connection.Sent);
    }

    [Fact]
    public async Task Reset_makes_the_next_prompt_of_that_conversation_start_a_new_session()
    {
        var processor = CreateProcessor();
        processor.Reset(new ResetFrame("c-1"));

        await processor.ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-stale"), _connection, CancellationToken.None);
        await processor.ProcessAsync(new PromptFrame("p-2", "c-1", "again", "s-default"), _connection, CancellationToken.None);

        Assert.Null(_runner.Requests[0].ResumeSessionId);
        Assert.Equal("s-default", _runner.Requests[1].ResumeSessionId);
    }

    [Fact]
    public async Task Reset_does_not_affect_other_conversations()
    {
        var processor = CreateProcessor();
        processor.Reset(new ResetFrame("c-other"));

        await processor.ProcessAsync(new PromptFrame("p-1", "c-1", "hello", "s-1"), _connection, CancellationToken.None);

        Assert.Equal("s-1", Assert.Single(_runner.Requests).ResumeSessionId);
    }
}
