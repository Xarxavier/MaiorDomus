using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

public class ProcessHookExecutorTests
{
    [Fact]
    public async Task Runs_the_command_with_its_argument_list_and_captures_output()
    {
        // dotnet is the one executable guaranteed on every machine that can run these tests.
        var hook = new HookDefinition("dotnet_version", "d", "dotnet", ["--version"], new Dictionary<string, string>(), TimeSpan.FromSeconds(30));

        var result = await new ProcessHookExecutor().ExecuteAsync(hook, hook.Args, TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Matches(@"^\d+\.\d+", result.StandardOutput);
    }

    [Fact]
    public async Task Missing_command_fails_to_start_instead_of_running_through_a_shell()
    {
        var hook = new HookDefinition("missing", "d", "maiordomus-command-that-does-not-exist", [], new Dictionary<string, string>(), TimeSpan.FromSeconds(5));
        var catalog = new HooksToolCatalog([hook], new ProcessHookExecutor());

        var result = await catalog.CallAsync("missing", null, TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
    }
}
