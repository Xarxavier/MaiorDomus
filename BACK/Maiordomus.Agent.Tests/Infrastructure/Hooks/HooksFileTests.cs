using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

public class HooksFileTests
{
    private const string ValidJson = """
        {
          "hooks": [
            {
              "name": "echo_text",
              "description": "Echo some text.",
              "command": "echo",
              "args": ["--", "{text}"],
              "parameters": { "text": "Text to echo." },
              "timeoutSeconds": 5
            },
            {
              "name": "uptime",
              "description": "Show uptime.",
              "command": "uptime"
            }
          ]
        }
        """;

    [Fact]
    public void Valid_file_loads_every_hook_with_defaults()
    {
        var hooks = HooksFile.Parse(ValidJson);

        Assert.Equal(2, hooks.Count);
        var echo = hooks[0];
        Assert.Equal("echo_text", echo.Name);
        Assert.Equal(["--", "{text}"], echo.Args);
        Assert.Equal("Text to echo.", echo.Parameters["text"]);
        Assert.Equal(TimeSpan.FromSeconds(5), echo.Timeout);
        Assert.Empty(hooks[1].Args);
        Assert.Empty(hooks[1].Parameters);
        Assert.Equal(TimeSpan.FromSeconds(30), hooks[1].Timeout);
    }

    [Fact]
    public void Missing_file_means_no_hooks()
    {
        Assert.Empty(HooksFile.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "hooks.json")));
    }

    [Fact]
    public void The_shipped_example_file_is_valid()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "hooks.example.json");

        Assert.NotEmpty(HooksFile.Load(path));
    }

    [Theory]
    [InlineData("""{"hooks":[{"name":"bad name","description":"d","command":"echo"}]}""", "name")]
    [InlineData("""{"hooks":[{"name":"a","description":"d","command":""}]}""", "command")]
    [InlineData("""{"hooks":[{"name":"a","description":"d","command":"echo"},{"name":"a","description":"d","command":"echo"}]}""", "duplicate")]
    [InlineData("""{"hooks":[{"name":"a","description":"d","command":"echo","args":["{missing}"]}]}""", "missing")]
    [InlineData("""{"hooks":[{"name":"a","description":"d","command":"echo","parameters":{"1bad":"x"}}]}""", "1bad")]
    [InlineData("""{"hooks":[{"name":"a","description":"d","command":"echo","timeoutSeconds":0}]}""", "timeoutSeconds")]
    [InlineData("""{"hooks":[{"name":"a","description":"d","command":"echo","timeoutSeconds":5000}]}""", "timeoutSeconds")]
    [InlineData("""{"hooks":[{"name":"a","command":"echo"}]}""", "description")]
    [InlineData("""{"hooks":"nope"}""", "hooks.json")]
    [InlineData("not json", "hooks.json")]
    public void Invalid_files_are_rejected_with_a_reason(string json, string expectedFragment)
    {
        var error = Assert.Throws<HooksFileException>(() => HooksFile.Parse(json));

        Assert.Contains(expectedFragment, error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
