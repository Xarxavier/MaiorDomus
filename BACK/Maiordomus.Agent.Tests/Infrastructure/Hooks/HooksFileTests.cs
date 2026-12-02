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

    [Theory]
    [InlineData("mail_read")]
    [InlineData("mail_send")]
    [InlineData("MAIL_x")]
    public void A_hook_with_the_built_in_mail_prefix_is_skipped_with_a_warning_and_the_others_still_load(string name)
    {
        var json = $$"""{"hooks":[{"name":"{{name}}","description":"d","command":"echo"},{"name":"uptime","description":"d","command":"uptime"}]}""";

        var result = HooksFile.ParseWithWarnings(json);

        Assert.Equal(["uptime"], result.Hooks.Select(h => h.Name));
        var warning = Assert.Single(result.Warnings);
        Assert.Contains(name, warning);
        Assert.Contains("reserved", warning);
    }

    [Fact]
    public void A_reserved_name_does_not_hide_other_errors_in_the_file()
    {
        Assert.Throws<HooksFileException>(() => HooksFile.Parse(
            """{"hooks":[{"name":"mail_x","description":"d","command":"echo"},{"name":"bad name","description":"d","command":"echo"}]}"""));
    }

    [Fact]
    public void Names_that_only_contain_mail_are_still_allowed()
    {
        var hooks = HooksFile.Parse("""{"hooks":[{"name":"send_mail","description":"d","command":"echo"},{"name":"mailbox","description":"d","command":"echo"}]}""");

        Assert.Equal(2, hooks.Count);
    }
}
