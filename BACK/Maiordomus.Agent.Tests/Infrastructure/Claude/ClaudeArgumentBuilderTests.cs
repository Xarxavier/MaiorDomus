using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

public class ClaudeArgumentBuilderTests
{
    private const string McpConfigPath = "mcp-config.json";
    private const string SettingsPath = "settings.json";
    private const string NewSession = "11111111-1111-1111-1111-111111111111";

    private static List<string> Build(string prompt = "hello", string? resume = null, string? model = null, bool tainted = false) =>
        [.. ClaudeArgumentBuilder.Build(new ClaudeRunArguments(prompt, resume, resume ?? NewSession, McpConfigPath, SettingsPath, model, tainted))];

    private static string[] After(List<string> args, string flag) =>
        [.. args.Skip(args.IndexOf(flag) + 1).TakeWhile(a => !a.StartsWith('-'))];

    [Fact]
    public void A_new_session_gets_its_id_up_front_and_the_full_guarded_flag_set()
    {
        Assert.Equal(
            [
                "-p",
                "--output-format", "stream-json",
                "--verbose",
                "--session-id", NewSession,
                "--mcp-config", McpConfigPath,
                "--strict-mcp-config",
                "--permission-mode", "dontAsk",
                "--allowedTools", "mcp__maiordomus__*", "mcp__hooks__*",
                "--tools", "Skill,ToolSearch",
                "--disallowedTools", .. ClaudeArgumentBuilder.DisallowedTools,
                "--settings", SettingsPath,
                "--",
                "hello",
            ],
            Build());
    }

    [Fact]
    public void The_run_streams_whole_messages_only_never_partial_text()
    {
        var args = Build(resume: "s-1", model: "sonnet", tainted: true);

        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--resume", "s-1"], args.Take(6));
        Assert.DoesNotContain("--include-partial-messages", args);
        Assert.DoesNotContain("json", args);
    }

    [Fact]
    public void Existing_session_is_resumed_without_a_new_id()
    {
        var args = Build(resume: "s-1");

        Assert.Equal("s-1", args[args.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--session-id", args);
    }

    [Fact]
    public void Model_is_passed_only_when_configured()
    {
        Assert.Equal("sonnet", Build(model: "sonnet")[Build(model: "sonnet").IndexOf("--model") + 1]);
        Assert.DoesNotContain("--model", Build(model: " "));
    }

    [Fact]
    public void A_clean_run_allows_the_two_mcp_servers()
    {
        Assert.Equal(["mcp__maiordomus__*", "mcp__hooks__*"], After(Build(), "--allowedTools"));
    }

    [Fact]
    public void A_run_that_starts_tainted_allows_only_the_read_only_mcp_tools()
    {
        var allowed = After(Build(resume: "s-1", tainted: true), "--allowedTools");

        Assert.Equal(ClaudeArgumentBuilder.TaintedAllowedTools, allowed);
        Assert.Contains("mcp__hooks__mail_read", allowed);
        Assert.Contains("mcp__maiordomus__mem_search", allowed);
        Assert.DoesNotContain(allowed, t => t.EndsWith('*'));
        Assert.DoesNotContain("mcp__maiordomus__mem_save", allowed);
        Assert.DoesNotContain("Skill", allowed);
    }

    [Fact]
    public void A_run_that_starts_tainted_does_not_get_the_skill_tool_at_all()
    {
        var args = Build(resume: "s-1", tainted: true);

        Assert.Equal("ToolSearch", args[args.IndexOf("--tools") + 1]);
    }

    [Fact]
    public void Only_skill_and_tool_search_remain_as_built_in_tools_and_the_dangerous_ones_are_denied()
    {
        var args = Build();

        Assert.Equal("Skill,ToolSearch", args[args.IndexOf("--tools") + 1]);
        Assert.Superset(new HashSet<string> { "Bash", "PowerShell", "Read", "Write", "Edit", "WebFetch", "WebSearch", "Agent" }, After(args, "--disallowedTools").ToHashSet());
    }

    [Fact]
    public void There_is_no_run_without_guard_settings()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            ClaudeArgumentBuilder.Build(new ClaudeRunArguments("hi", null, NewSession, McpConfigPath, " ", null, false)));
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("hi; rm -rf ~")]
    [InlineData("\"quoted\" && echo $HOME")]
    public void Prompt_text_is_a_single_argument_after_the_end_of_options_marker(string prompt)
    {
        var args = Build(prompt);

        Assert.Equal("--", args[^2]);
        Assert.Equal(prompt, args[^1]);
        Assert.Single(args, a => a == prompt);
    }
}
