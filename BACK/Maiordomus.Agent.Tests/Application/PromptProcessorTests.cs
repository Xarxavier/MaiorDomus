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
