using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

public class ClaudeOutputParserTests
{
    [Fact]
    public void Success_output_yields_result_and_session()
    {
        const string stdout = """
            {"type":"result","subtype":"success","is_error":false,"duration_ms":1200,"result":"Hello!","session_id":"abc-123","total_cost_usd":0.01}
            """;

        Assert.Equal(ClaudeRunResult.Success("Hello!", "abc-123"), ClaudeOutputParser.Parse(stdout));
    }

    [Fact]
    public void Leading_noise_lines_before_the_json_are_tolerated()
    {
        const string stdout = "some warning\n{\"type\":\"result\",\"is_error\":false,\"result\":\"ok\",\"session_id\":\"s\"}\n";

        Assert.Equal(ClaudeRunResult.Success("ok", "s"), ClaudeOutputParser.Parse(stdout));
    }

    [Fact]
    public void Pretty_printed_output_is_accepted()
    {
        const string stdout = "{\n  \"type\": \"result\",\n  \"is_error\": false,\n  \"result\": \"ok\",\n  \"session_id\": \"s\"\n}\n";

        Assert.Equal(ClaudeRunResult.Success("ok", "s"), ClaudeOutputParser.Parse(stdout));
    }

    /// <summary>The shape verified against Claude Code 2.1.339 with <c>--output-format stream-json --verbose</c>.</summary>
    private const string Stream = """
        {"type":"system","subtype":"init","session_id":"abc-123","tools":["ToolSearch"]}
        {"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu-1","name":"mcp__maiordomus__mem_search","input":{"query":"x"}}]},"session_id":"abc-123"}
        {"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu-1","content":"found"}]},"session_id":"abc-123"}
        {"type":"rate_limit_event","session_id":"abc-123"}
        {"type":"assistant","message":{"content":[{"type":"text","text":"Hello!"}]},"session_id":"abc-123"}
        {"type":"result","subtype":"success","is_error":false,"result":"Hello!","session_id":"abc-123","num_turns":2}
        """;

    [Fact]
    public void A_stream_yields_the_last_result_line()
    {
        Assert.Equal(ClaudeRunResult.Success("Hello!", "abc-123"), ClaudeOutputParser.Parse(Stream));
    }

    [Fact]
    public void Lines_after_the_result_that_are_not_results_are_not_taken_as_the_reply()
    {
        var stdout = Stream + "\n" + """{"type":"system","subtype":"status","result":"not the reply","session_id":"other"}""" + "\n";

        Assert.Equal(ClaudeRunResult.Success("Hello!", "abc-123"), ClaudeOutputParser.Parse(stdout));
    }

    [Fact]
    public void A_stream_without_a_result_line_is_a_failure()
    {
        var stdout = string.Join('\n', Stream.Split('\n').Where(l => !l.Contains("\"type\":\"result\"", StringComparison.Ordinal)));

        Assert.Equal(ClaudeRunStatus.Failed, ClaudeOutputParser.Parse(stdout).Status);
    }

    [Fact]
    public void A_stream_whose_last_result_is_an_error_is_a_failure()
    {
        var stdout = Stream + "\n" + """{"type":"result","subtype":"error_max_turns","is_error":true,"session_id":"abc-123"}""";

        var result = ClaudeOutputParser.Parse(stdout);

        Assert.Equal(ClaudeRunStatus.Failed, result.Status);
        Assert.Contains("error_max_turns", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Is_error_output_is_a_failure()
    {
        const string stdout = """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"boom","session_id":"abc"}""";

        var result = ClaudeOutputParser.Parse(stdout);

        Assert.Equal(ClaudeRunStatus.Failed, result.Status);
    }

    /// <summary>What Claude Code 2.1.330 prints on stdout for <c>-p --resume</c> of a session missing on this machine.</summary>
    private const string MissingSession = """
        {"type":"result","subtype":"error_during_execution","duration_ms":0,"is_error":true,"num_turns":0,"session_id":"00000000-1111-2222-3333-444444444444","errors":["No conversation found with session ID: 00000000-1111-2222-3333-444444444444"]}
        """;

    [Fact]
    public void A_result_whose_error_is_a_missing_session_is_session_not_found()
    {
        var result = ClaudeOutputParser.Parse(MissingSession);

        Assert.Equal(ClaudeRunStatus.SessionNotFound, result.Status);
        Assert.Null(result.Text);
        Assert.Null(result.SessionId);
    }

    [Fact]
    public void A_result_with_other_errors_is_only_a_failure()
    {
        const string stdout = """{"type":"result","subtype":"error_during_execution","is_error":true,"session_id":"abc","errors":["API Error: 529 Overloaded"]}""";

        Assert.Equal(ClaudeRunStatus.Failed, ClaudeOutputParser.Parse(stdout).Status);
    }

    [Theory]
    [InlineData("No conversation found with session ID: abc-123\n", true)]
    [InlineData("warning: x\nNo conversation found with session ID: abc-123", true)]
    [InlineData("No conversation found", false)]
    [InlineData("API Error: session ID abc-123 rejected", false)]
    [InlineData("", false)]
    public void Only_the_missing_session_message_is_recognised(string text, bool expected)
    {
        Assert.Equal(expected, ClaudeOutputParser.IsSessionNotFound(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("""{"type":"result","is_error":false,"session_id":"s"}""")]
    [InlineData("""{"type":"result","is_error":false,"result":"ok"}""")]
    [InlineData("""{"type":"result","is_error":false,"result":42,"session_id":"s"}""")]
    [InlineData("[1,2]")]
    public void Malformed_output_is_a_failure(string stdout)
    {
        Assert.Equal(ClaudeRunStatus.Failed, ClaudeOutputParser.Parse(stdout).Status);
    }

    [Theory]
    [InlineData("2.1.332 (Claude Code)", "2.1.332")]
    [InlineData("2.0.1\n", "2.0.1")]
    [InlineData("", "unknown")]
    public void Version_output_is_reduced_to_the_version_number(string output, string expected)
    {
        Assert.Equal(expected, ClaudeOutputParser.ParseVersion(output));
    }
}
