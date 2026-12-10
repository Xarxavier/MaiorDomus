using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure.Guard;
using Maiordomus.Agent.Protocol;
using Maiordomus.Agent.Tests.Support;
using Microsoft.Extensions.Time.Testing;

namespace Maiordomus.Agent.Tests.Application;

/// <summary>
/// Agent 0.7.0 puts the server's conversation context in front of a run that starts a new Claude session, and the catch-up
/// in front of a resumed one. Both are untrusted data: never logged, ignored over their protocol limits.
/// </summary>
public class PromptContextTests
{
    private const string Context = "<maiordomus_context>earlier</maiordomus_context>";
    private const string CatchUp = "<maiordomus_catch_up>elsewhere</maiordomus_catch_up>";

    private readonly FakeClaudeRunner _runner = new();
    private readonly FakeAgentConnection _connection = new();
    private readonly List<string> _log = [];

    private PromptProcessor Processor() => new(_runner, new FakeTimeProvider(), TimeSpan.FromMinutes(10), _log.Add);

    private static PromptFrame Frame(string? session, string? context = Context, string? catchUp = null, bool summaryDue = false, bool tainted = false) =>
        new("p-1", "c-1", "what now?", session, tainted, context, catchUp, summaryDue);

    [Fact]
    public async Task A_new_session_gets_the_context_then_the_label_then_the_users_text()
    {
        await Processor().ProcessAsync(Frame(null, catchUp: CatchUp), _connection, CancellationToken.None);

        Assert.Equal($"{Context}\n\nCurrent message:\nwhat now?", Assert.Single(_runner.Requests).Prompt);
    }

    [Fact]
    public async Task A_resumed_session_gets_only_the_catch_up_or_the_bare_text()
    {
        await Processor().ProcessAsync(Frame("s-1", catchUp: CatchUp), _connection, CancellationToken.None);
        await Processor().ProcessAsync(Frame("s-1"), _connection, CancellationToken.None);

        Assert.Equal($"{CatchUp}\n\nCurrent message:\nwhat now?", _runner.Requests[0].Prompt);
        Assert.Equal("what now?", _runner.Requests[1].Prompt);
    }

    [Fact]
    public async Task A_missing_session_is_retried_as_a_new_one_with_the_context_not_the_catch_up()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing") with { Tainted = true });
        _runner.Returns(ClaudeRunResult.Success("fresh", "s-new"));

        await Processor().ProcessAsync(Frame("s-gone", catchUp: CatchUp, summaryDue: true, tainted: true), _connection, CancellationToken.None);

        // The resumed (tainted) run got the catch-up and no summary request; the clean retry gets the context and the request.
        Assert.Equal($"{CatchUp}\n\nCurrent message:\nwhat now?", _runner.Requests[0].Prompt);
        Assert.Equal($"{Context}\n\nCurrent message:\nwhat now?\n\n{PromptPreambleLine}", _runner.Requests[1].Prompt);
        Assert.Null(_runner.Requests[1].ResumeSessionId);
        Assert.False(_runner.Requests[1].SessionTainted);
    }

    [Fact]
    public async Task After_a_local_reset_the_run_starts_new_with_the_context()
    {
        var processor = Processor();
        processor.Reset(new ResetFrame("c-1"));

        await processor.ProcessAsync(Frame("s-old", catchUp: CatchUp), _connection, CancellationToken.None);

        var request = Assert.Single(_runner.Requests);
        Assert.Null(request.ResumeSessionId);
        Assert.StartsWith(Context, request.Prompt);
    }

    [Fact]
    public async Task An_old_server_without_context_runs_the_bare_text_as_before()
    {
        await Processor().ProcessAsync(Frame(null, context: null), _connection, CancellationToken.None);

        Assert.Equal("what now?", Assert.Single(_runner.Requests).Prompt);
    }

    [Fact]
    public async Task The_summary_line_is_appended_when_due_but_not_to_a_run_that_starts_tainted()
    {
        await Processor().ProcessAsync(Frame("s-1", summaryDue: true), _connection, CancellationToken.None);
        await Processor().ProcessAsync(Frame("s-1", summaryDue: true, tainted: true), _connection, CancellationToken.None);

        Assert.Equal($"what now?\n\n{PromptPreambleLine}", _runner.Requests[0].Prompt);
        Assert.Equal("what now?", _runner.Requests[1].Prompt);
    }

    [Fact]
    public async Task Fields_over_their_protocol_limit_are_ignored_and_only_their_length_is_logged()
    {
        var hugeContext = "SECRET" + new string('c', PromptProcessor.MaxContextLength);
        var hugeCatchUp = "SECRET" + new string('u', PromptProcessor.MaxCatchUpLength);

        await Processor().ProcessAsync(Frame(null, hugeContext), _connection, CancellationToken.None);
        await Processor().ProcessAsync(Frame("s-1", catchUp: hugeCatchUp), _connection, CancellationToken.None);

        Assert.Equal(["what now?", "what now?"], _runner.Requests.Select(r => r.Prompt));
        Assert.Equal(2, _log.Count);
        Assert.All(_log, line => Assert.DoesNotContain("SECRET", line));
        Assert.Contains($"{hugeContext.Length} characters", _log[0]);
    }

    [Fact]
    public async Task Nothing_of_the_context_or_the_users_text_reaches_the_log_or_the_reply()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing"));
        _runner.Returns(ClaudeRunResult.Failure("boom"));

        await Processor().ProcessAsync(Frame("s-gone", catchUp: CatchUp), _connection, CancellationToken.None);

        Assert.All(_log, line =>
        {
            Assert.DoesNotContain("earlier", line);
            Assert.DoesNotContain("elsewhere", line);
            Assert.DoesNotContain("what now?", line);
        });
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeFailed)], _connection.Sent);
    }

    [Fact]
    public async Task A_missing_session_marked_for_requeue_is_reported_instead_of_retried_without_context()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing") with { Tainted = true });

        await Processor().ProcessAsync(Frame("s-gone", context: null, tainted: true) with { RequeueOnMissingSession = true }, _connection, CancellationToken.None);

        Assert.Single(_runner.Requests);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeSessionNotFound, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task A_missing_session_stopped_by_the_user_is_answered_as_cancelled_not_handed_back()
    {
        using var stop = new CancellationTokenSource();
        var handedBack = false;
        _runner.Runs(async (_, _) =>
        {
            await stop.CancelAsync();
            return ClaudeRunResult.SessionNotFound("missing") with { Tainted = true };
        });

        var requeued = await Processor().ProcessAsync(
            Frame("s-gone", context: null) with { RequeueOnMissingSession = true }, _connection, CancellationToken.None, stop.Token,
            () => handedBack = true);

        Assert.False(requeued);
        Assert.False(handedBack);
        Assert.Single(_runner.Requests);
        Assert.Equal([new ErrorFrame("p-1", ErrorFrame.ClaudeCancelled, Tainted: true)], _connection.Sent);
    }

    [Fact]
    public async Task Without_the_requeue_mark_a_missing_session_is_still_retried_here_as_with_older_servers()
    {
        _runner.Returns(ClaudeRunResult.SessionNotFound("missing"));
        _runner.Returns(ClaudeRunResult.Success("fresh", "s-new"));

        await Processor().ProcessAsync(Frame("s-gone", context: null), _connection, CancellationToken.None);

        Assert.Equal(2, _runner.Requests.Count);
        Assert.Equal([new ReplyFrame("p-1", "fresh", "s-new")], _connection.Sent);
    }

    [Fact]
    public void The_prompt_frame_reads_the_requeue_mark()
    {
        var marked = Assert.IsType<PromptFrame>(FrameSerializer.Deserialize(
            """{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":"s","requeueOnMissingSession":true}"""));
        var bare = Assert.IsType<PromptFrame>(FrameSerializer.Deserialize(
            """{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":"s"}"""));

        Assert.True(marked.RequeueOnMissingSession);
        Assert.False(bare.RequeueOnMissingSession);
    }

    [Fact]
    public void The_conversation_tools_follow_the_taint_rule_of_the_guard()
    {
        Assert.Equal(GuardVerdict.Allow, ToolGuard.DecideTool("mcp__maiordomus__conversation_history", TaintState.Tainted).Verdict);
        Assert.Equal(GuardVerdict.Allow, ToolGuard.DecideTool("mcp__maiordomus__conversation_search", TaintState.Tainted).Verdict);
        Assert.Equal(GuardVerdict.Deny, ToolGuard.DecideTool("mcp__maiordomus__conversation_summary_save", TaintState.Tainted).Verdict);
        Assert.Equal(GuardVerdict.Allow, ToolGuard.DecideTool("mcp__maiordomus__conversation_summary_save", TaintState.Clean).Verdict);
        Assert.DoesNotContain("mcp__maiordomus__conversation_summary_save", Maiordomus.Agent.Infrastructure.Claude.ClaudeArgumentBuilder.TaintedAllowedTools);
    }

    [Fact]
    public void The_prompt_frame_reads_the_context_fields_and_defaults_without_them()
    {
        var full = Assert.IsType<PromptFrame>(FrameSerializer.Deserialize(
            """{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":null,"context":"ctx","catchUp":"cu","summaryDue":true}"""));
        var bare = Assert.IsType<PromptFrame>(FrameSerializer.Deserialize(
            """{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":"s","context":"","summaryDue":"yes"}"""));

        Assert.Equal(("ctx", "cu", true), (full.Context, full.CatchUp, full.SummaryDue));
        Assert.Equal((null, null, false), (bare.Context, bare.CatchUp, bare.SummaryDue));
    }

    private static string PromptPreambleLine => Maiordomus.Shared.PromptPreamble.SummaryDueLine;
}
