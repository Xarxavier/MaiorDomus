using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

public class ClaudeStreamLinesTests
{
    private readonly List<string> _tools = [];

    private ClaudeStreamLines Lines() => new(_tools.Add);

    [Fact]
    public void Only_result_lines_are_kept()
    {
        var lines = Lines();

        Assert.True(lines.Accept("""{"type":"result","subtype":"success","is_error":false,"result":"hi","session_id":"s"}"""));
        Assert.True(lines.Accept("""{"session_id":"s","type":"result"}"""));
        Assert.False(lines.Accept("""{"type":"system","subtype":"init","session_id":"s"}"""));
        Assert.False(lines.Accept("""{"type":"assistant","message":{"content":[{"type":"text","text":"result"}]}}"""));
        Assert.False(lines.Accept("""{"type":"user","result":"x","session_id":"s"}"""));
        Assert.False(lines.Accept("""{"type":"rate_limit_event"}"""));
        Assert.False(lines.Accept("some warning on stdout"));
        Assert.False(lines.Accept("""{"type":"result" """));
        Assert.False(lines.Accept("[1]"));
        Assert.False(lines.Accept(""));
    }

    [Fact]
    public void Each_tool_use_block_is_reported_once_by_name_and_text_never()
    {
        var lines = Lines();

        lines.Accept("""{"type":"assistant","message":{"id":"m-1","content":[{"type":"text","text":"Let me check mem_search"},{"type":"tool_use","id":"tu-1","name":"mcp__maiordomus__mem_search","input":{"query":"secret"}}]}}""");
        // Claude Code may print the same message again as it grows: a block already seen is not reported twice.
        lines.Accept("""{"type":"assistant","message":{"id":"m-1","content":[{"type":"tool_use","id":"tu-1","name":"mcp__maiordomus__mem_search","input":{}}]}}""");
        lines.Accept("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu-2","name":"ToolSearch"},{"type":"tool_use","id":"tu-3","name":"mcp__maiordomus__finance_list"}]}}""");
        lines.Accept("""{"type":"user","message":{"content":[{"type":"tool_use","id":"tu-4","name":"not_from_claude"}]}}""");

        Assert.Equal(["mcp__maiordomus__mem_search", "ToolSearch", "mcp__maiordomus__finance_list"], _tools);
    }

    [Fact]
    public void Odd_tool_use_blocks_are_skipped_and_one_without_an_id_is_still_reported()
    {
        var lines = Lines();

        lines.Accept("""{"type":"assistant","message":{"content":[{"type":"tool_use","name":42},{"type":"tool_use"},"text",{"type":"tool_use","name":"mem_save"}]}}""");
        lines.Accept("""{"type":"assistant","message":{"content":"plain"}}""");
        lines.Accept("""{"type":"assistant","message":"nothing"}""");
        lines.Accept("""{"type":"assistant"}""");

        Assert.Equal(["mem_save"], _tools);
    }

    [Fact]
    public void Huge_non_result_lines_are_skipped_without_reporting_and_huge_results_are_still_kept()
    {
        var lines = Lines();
        var huge = new string('x', ClaudeStreamLines.MaxParsedChars + 1);

        Assert.False(lines.Accept($$$"""{"type":"user","message":{"content":[{"type":"tool_result","content":"{{{huge}}}"}]}}"""));
        Assert.False(lines.Accept($$$"""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu-1","name":"mem_search","input":{"q":"{{{huge}}}"}}]}}"""));
        Assert.True(lines.Accept($$"""{"type":"result","subtype":"success","result":"{{huge}}","session_id":"s"}"""));
        // The type far from the start (past the peeked prefix): parsed whole, as before.
        Assert.True(lines.Accept($$"""{"session_id":"s","pad":"{{new string('p', 10_000)}}","type":"result"}"""));

        Assert.Empty(_tools);
    }

    [Fact]
    public void Assistant_lines_without_a_tool_use_and_other_types_report_nothing()
    {
        var lines = Lines();

        Assert.False(lines.Accept("""{"type":"assistant","message":{"content":[{"type":"text","text":"mem_search"}]}}"""));
        Assert.False(lines.Accept("""{"type":"user","message":{"content":[{"type":"tool_use","id":"tu-9","name":"x"}]}}"""));
        Assert.False(lines.Accept("""{"type":"system","subtype":"init","tools":["tool_use"]}"""));
        Assert.True(lines.Accept("""{"type":"result","result":"tool_use"}"""));

        Assert.Empty(_tools);
    }
}
