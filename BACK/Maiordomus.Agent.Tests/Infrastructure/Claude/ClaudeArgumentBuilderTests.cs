using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

public class ClaudeArgumentBuilderTests
{
    private const string McpConfigPath = "mcp-config.json";

    [Fact]
    public void New_session_has_no_resume_flag()
    {
        var args = ClaudeArgumentBuilder.Build("hello", null, McpConfigPath, null);

        Assert.DoesNotContain("--resume", args);
        Assert.Equal(
            [
                "-p",
                "--output-format", "json",
                "--mcp-config", McpConfigPath,
                "--strict-mcp-config",
                "--permission-mode", "dontAsk",
                "--allowedTools", "mcp__maiordomus__*", "mcp__hooks__*",
                "--",
                "hello",
            ],
            args);
    }

    [Fact]
    public void Existing_session_is_resumed()
    {
        var args = ClaudeArgumentBuilder.Build("hello", "s-1", McpConfigPath, null).ToList();

        var index = args.IndexOf("--resume");
        Assert.True(index >= 0);
        Assert.Equal("s-1", args[index + 1]);
    }

    [Fact]
    public void Model_is_passed_only_when_configured()
    {
        var withModel = ClaudeArgumentBuilder.Build("hello", null, McpConfigPath, "sonnet").ToList();
        var withoutModel = ClaudeArgumentBuilder.Build("hello", null, McpConfigPath, " ");

        Assert.Equal("sonnet", withModel[withModel.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--model", withoutModel);
    }

    [Fact]
    public void Allowed_tools_are_only_the_two_mcp_servers()
    {
        var args = ClaudeArgumentBuilder.Build("hello", null, McpConfigPath, null).ToList();

        var start = args.IndexOf("--allowedTools") + 1;
        var tools = args.Skip(start).TakeWhile(a => !a.StartsWith('-')).ToArray();
        Assert.Equal(["mcp__maiordomus__*", "mcp__hooks__*"], tools);
    }

    [Theory]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("hi; rm -rf ~")]
    [InlineData("\"quoted\" && echo $HOME")]
    public void Prompt_text_is_a_single_argument_after_the_end_of_options_marker(string prompt)
    {
        var args = ClaudeArgumentBuilder.Build(prompt, null, McpConfigPath, null);

        Assert.Equal("--", args[^2]);
        Assert.Equal(prompt, args[^1]);
        Assert.Single(args, a => a == prompt);
    }
}
