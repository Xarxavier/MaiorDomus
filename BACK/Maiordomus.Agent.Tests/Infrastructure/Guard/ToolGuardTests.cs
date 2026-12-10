using Maiordomus.Agent.Cli;
using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Tests.Infrastructure.Guard;

public sealed class ToolGuardTests : IDisposable
{
    private readonly RunTaint _run = RunTaint.Create(tainted: false);

    public void Dispose() => _run.Delete();

    private static string Input(string tool) =>
        """{"session_id":"s","hook_event_name":"PreToolUse","tool_name":""" + System.Text.Json.JsonSerializer.Serialize(tool) + ""","tool_input":{}}""";

    [Theory]
    [InlineData("mcp__maiordomus__mem_save")]
    [InlineData("mcp__maiordomus__terminal_send")]
    [InlineData("mcp__hooks__deploy")]
    [InlineData("mcp__hooks__mail_read")]
    [InlineData("SomeFutureTool")]
    public void A_clean_run_allows_every_tool_and_leaves_permissions_to_claude(string tool)
    {
        Assert.Equal(GuardDecision.Allow, ToolGuard.Decide(Input(tool), TaintState.Clean));
    }

    [Theory]
    [InlineData("ToolSearch")]
    [InlineData("mcp__hooks__mail_accounts")]
    [InlineData("mcp__hooks__mail_folders")]
    [InlineData("mcp__hooks__mail_search")]
    [InlineData("mcp__hooks__mail_read")]
    [InlineData("mcp__maiordomus__mem_search")]
    [InlineData("mcp__maiordomus__mem_get")]
    [InlineData("mcp__maiordomus__mem_context")]
    [InlineData("mcp__maiordomus__note_search")]
    [InlineData("mcp__maiordomus__reminder_list")]
    [InlineData("mcp__maiordomus__finance_account_list")]
    [InlineData("mcp__maiordomus__finance_transaction_query")]
    [InlineData("mcp__maiordomus__finance_budget_status")]
    [InlineData("mcp__maiordomus__terminal_tabs")]
    public void A_tainted_run_allows_the_read_only_allowlist(string tool)
    {
        Assert.True(ToolGuard.Decide(Input(tool), TaintState.Tainted).Allowed);
    }

    [Theory]
    [InlineData("mcp__maiordomus__mem_save")]
    [InlineData("mcp__maiordomus__mem_delete")]
    [InlineData("mcp__maiordomus__mem_pin")]
    [InlineData("mcp__maiordomus__note_save")]
    [InlineData("mcp__maiordomus__note_delete")]
    [InlineData("mcp__maiordomus__reminder_create")]
    [InlineData("mcp__maiordomus__reminder_complete")]
    [InlineData("mcp__maiordomus__finance_transaction_add")]
    [InlineData("mcp__maiordomus__finance_account_upsert")]
    [InlineData("mcp__maiordomus__finance_budget_set")]
    [InlineData("mcp__maiordomus__message_react")]
    [InlineData("mcp__maiordomus__terminal_send")]
    [InlineData("mcp__maiordomus__terminal_open_tab")]
    [InlineData("mcp__maiordomus__terminal_update")]
    [InlineData("mcp__maiordomus__repo_clone")]
    [InlineData("mcp__hooks__deploy")]
    [InlineData("Bash")]
    [InlineData("WebFetch")]
    [InlineData("mcp__maiordomus__some_future_tool")]
    [InlineData("mcp__hooks__mail_send")]
    [InlineData("mcp__other__mail_read")]
    [InlineData("Skill")]
    [InlineData("skill")]
    public void A_tainted_run_blocks_everything_else_by_default(string tool)
    {
        var decision = ToolGuard.Decide(Input(tool), TaintState.Tainted);

        Assert.False(decision.Allowed);
        Assert.Contains("email content was read", decision.Reason);
    }

    [Theory]
    [InlineData("Clean")]
    [InlineData("Tainted")]
    [InlineData("Unknown")]
    public void Malformed_input_is_blocked_whatever_the_state(string stateName)
    {
        var state = Enum.Parse<TaintState>(stateName);
        foreach (var input in new[] { "", "not json", "[]", """{"tool_input":{}}""", """{"tool_name":42}""", """{"tool_name":""}""" })
        {
            Assert.False(ToolGuard.Decide(input, state).Allowed, input);
        }

        Assert.False(ToolGuard.Decide(null, state).Allowed);
        Assert.False(ToolGuard.Decide(Input(new string('a', ToolGuard.MaxInputChars)), state).Allowed);
    }

    [Theory]
    [InlineData("ToolSearch")]
    [InlineData("mcp__hooks__mail_read")]
    [InlineData("mcp__maiordomus__mem_save")]
    public void An_unreadable_state_blocks_every_tool(string tool)
    {
        Assert.False(ToolGuard.Decide(Input(tool), TaintState.Unknown).Allowed);
    }

    [Fact]
    public void Decisions_are_verdicts_so_a_future_confirm_policy_only_adds_one()
    {
        Assert.Equal(GuardVerdict.Allow, ToolGuard.Decide(Input("mcp__hooks__mail_read"), TaintState.Tainted).Verdict);
        Assert.Equal(GuardVerdict.Deny, ToolGuard.Decide(Input("mcp__maiordomus__note_save"), TaintState.Tainted).Verdict);
        Assert.True(ToolGuard.IsReadOnly("mcp__maiordomus__note_search"));
        Assert.False(ToolGuard.IsReadOnly("Skill"));
    }

    [Fact]
    public void The_command_exits_0_to_allow_and_2_with_the_reason_on_stderr_to_block()
    {
        var error = new StringWriter();

        Assert.Equal(0, GuardCommand.Run(["--state", _run.Directory], new StringReader(Input("mcp__maiordomus__mem_save")), error));
        _run.MarkTainted("test");
        Assert.Equal(0, GuardCommand.Run(["--state", _run.Directory], new StringReader(Input("mcp__hooks__mail_read")), error));
        Assert.Equal("", error.ToString());

        Assert.Equal(GuardCommand.Block, GuardCommand.Run(["--state", _run.Directory], new StringReader(Input("mcp__maiordomus__mem_save")), error));
        Assert.Contains("email content was read", error.ToString());
    }

    [Fact]
    public void Without_arguments_the_command_reads_the_run_state_from_the_environment()
    {
        string? Env(string name) => name == RunTaint.EnvironmentVariable ? _run.Directory : null;

        Assert.Equal(0, GuardCommand.Run([], new StringReader(Input("mcp__maiordomus__mem_save")), TextWriter.Null, Env));
        _run.MarkTainted("test");
        Assert.Equal(GuardCommand.Block, GuardCommand.Run([], new StringReader(Input("mcp__maiordomus__mem_save")), TextWriter.Null, Env));
    }

    [Fact]
    public void The_command_fails_closed_without_state_with_a_missing_state_or_bad_input()
    {
        var missing = Path.Combine(Path.GetTempPath(), RunTaint.DirectoryPrefix + "missing-" + Guid.NewGuid().ToString("N"));

        Assert.Equal(GuardCommand.Block, GuardCommand.Run([], new StringReader(Input("Skill")), TextWriter.Null, _ => null));
        Assert.Equal(GuardCommand.Block, GuardCommand.Run(["--state"], new StringReader(Input("Skill")), TextWriter.Null, _ => _run.Directory));
        Assert.Equal(GuardCommand.Block, GuardCommand.Run(["--state", missing], new StringReader(Input("Skill")), TextWriter.Null));
        Assert.Equal(GuardCommand.Block, GuardCommand.Run(["--state", _run.Directory], new StringReader("{"), TextWriter.Null));
        Assert.Equal(GuardCommand.Block, GuardCommand.Run(["--state", _run.Directory], new ThrowingReader(), TextWriter.Null));
    }

    private sealed class ThrowingReader : TextReader
    {
        public override int Read(char[] buffer, int index, int count) => throw new IOException("stdin broke");
    }
}
