using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Hooks;
using ModelContextProtocol.Protocol;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

public class HooksToolCatalogTests
{
    private static readonly HookDefinition Echo = new(
        "echo_text",
        "Echo some text.",
        "echo",
        ["{text}"],
        new Dictionary<string, string> { ["text"] = "Text to echo." },
        TimeSpan.FromSeconds(5));

    private readonly RecordingExecutor _executor = new();

    [Fact]
    public void Lists_one_tool_per_hook_with_a_string_schema()
    {
        var tools = new HooksToolCatalog([Echo], _executor).ListTools();

        var tool = Assert.Single(tools);
        Assert.Equal("echo_text", tool.Name);
        Assert.Equal("Echo some text.", tool.Description);
        var schema = tool.InputSchema;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("string", schema.GetProperty("properties").GetProperty("text").GetProperty("type").GetString());
        Assert.Equal("Text to echo.", schema.GetProperty("properties").GetProperty("text").GetProperty("description").GetString());
        Assert.Equal(["text"], schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public async Task Calling_a_hook_executes_it_with_substituted_arguments()
    {
        _executor.Result = new HookExecutionResult(0, "hi\n", "", TimedOut: false);

        var result = await new HooksToolCatalog([Echo], _executor).CallAsync("echo_text", Args("""{"text":"hi"}"""), CancellationToken.None);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(["hi"], _executor.Arguments);
        Assert.Contains("exitCode: 0", Text(result));
        Assert.Contains("hi", Text(result));
    }

    [Fact]
    public async Task Non_zero_exit_is_an_error_result()
    {
        _executor.Result = new HookExecutionResult(3, "", "bad", TimedOut: false);

        var result = await new HooksToolCatalog([Echo], _executor).CallAsync("echo_text", Args("""{"text":"hi"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("exitCode: 3", Text(result));
        Assert.Contains("bad", Text(result));
    }

    [Fact]
    public async Task Unknown_hook_is_an_error_and_executes_nothing()
    {
        var result = await new HooksToolCatalog([Echo], _executor).CallAsync("rm_everything", Args("{}"), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("Unknown hook", Text(result));
        Assert.Null(_executor.Arguments);
    }

    [Fact]
    public async Task Non_string_argument_is_an_error_and_executes_nothing()
    {
        var result = await new HooksToolCatalog([Echo], _executor).CallAsync("echo_text", Args("""{"text":42}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Null(_executor.Arguments);
    }

    [Fact]
    public async Task Nul_argument_is_an_error_and_executes_nothing()
    {
        var result = await new HooksToolCatalog([Echo], _executor).CallAsync("echo_text", Args("""{"text":"a\u0000b"}"""), CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Null(_executor.Arguments);
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static string Text(CallToolResult result) =>
        string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private sealed class RecordingExecutor : IHookExecutor
    {
        public IReadOnlyList<string>? Arguments { get; private set; }

        public HookExecutionResult Result { get; set; } = new(0, "", "", TimedOut: false);

        public Task<HookExecutionResult> ExecuteAsync(HookDefinition hook, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Arguments = arguments;
            return Task.FromResult(Result);
        }
    }
}
