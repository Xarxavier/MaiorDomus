using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Tests.Infrastructure;

/// <summary>
/// Resolution runs against a fake file system and a chosen OS, so the Windows rules are checked on
/// every OS. Paths are built under the temp folder only to be absolute; nothing is created there.
/// </summary>
public class CommandResolverTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "maiordomus-fake-root");
    private static readonly string Tools = Path.Combine(Root, "tools");
    private static readonly string Scripts = Path.Combine(Root, "scripts");

    private static CommandResolver Resolver(bool isWindows, params string[] files)
    {
        var existing = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        return new CommandResolver(new CommandEnvironment(isWindows, Root, [Scripts, Tools], [".COM", ".EXE", ".BAT", ".CMD"], existing.Contains));
    }

    [Fact]
    public void A_bare_name_is_searched_in_order_trying_executable_extensions_on_Windows()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Tools, "backup.EXE"));

        Assert.Equal(Path.Combine(Tools, "backup.EXE"), resolver.Resolve("backup"));
        Assert.Null(resolver.Resolve("missing"));
    }

    [Fact]
    public void A_name_with_an_extension_is_tried_as_is_first()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Tools, "tool.v2"), Path.Combine(Tools, "tool.v2.EXE"));

        Assert.Equal(Path.Combine(Tools, "tool.v2"), resolver.Resolve("tool.v2"));
    }

    [Fact]
    public void A_relative_path_resolves_against_the_current_folder_without_searching()
    {
        var resolver = Resolver(isWindows: false, Path.Combine(Root, "bin", "tool"), Path.Combine(Tools, "tool"));

        Assert.Equal(Path.Combine(Root, "bin", "tool"), resolver.Resolve("bin/tool"));
    }

    [Fact]
    public void Outside_Windows_no_extension_is_appended()
    {
        var resolver = Resolver(isWindows: false, Path.Combine(Tools, "backup.cmd"));

        Assert.Null(resolver.Resolve("backup"));
        Assert.False(resolver.IsShellScript("backup.cmd", out _));
    }

    [Theory]
    [InlineData("backup")]
    [InlineData("backup.cmd")]
    [InlineData("BACKUP.CMD")]
    [InlineData("backup.bat")]
    [InlineData("scripts/backup.cmd")]
    public void Batch_scripts_are_refused_on_Windows_however_they_are_named(string command)
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Scripts, "backup.cmd"), Path.Combine(Scripts, "backup.bat"), Path.Combine(Root, "scripts", "backup.cmd"));

        Assert.True(resolver.IsShellScript(command, out _));
        Assert.Throws<ShellScriptCommandException>(() => resolver.ResolveForStart(command));
    }

    [Fact]
    public void A_batch_script_found_before_an_executable_of_the_same_name_is_refused()
    {
        // The shell would run the first match, so the script shadows the executable further down PATH.
        var resolver = Resolver(isWindows: true, Path.Combine(Scripts, "claude.cmd"), Path.Combine(Tools, "claude.exe"));

        var error = Assert.Throws<ShellScriptCommandException>(() => resolver.ResolveForStart("claude"));

        Assert.Equal(Path.Combine(Scripts, "claude.cmd"), error.ResolvedPath, ignoreCase: true);
    }

    [Fact]
    public void An_unresolved_batch_name_is_still_refused_and_anything_else_starts_unchanged()
    {
        var resolver = Resolver(isWindows: true);

        Assert.Throws<ShellScriptCommandException>(() => resolver.ResolveForStart("nowhere.bat"));
        Assert.Equal("nowhere", resolver.ResolveForStart("nowhere"));
    }

    [Fact]
    public void A_native_executable_starts_by_its_resolved_full_path()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Tools, "claude.exe"));

        Assert.Equal(Path.Combine(Tools, "claude.exe"), resolver.ResolveForStart("claude"), ignoreCase: true);
    }

    [Fact]
    public void A_hooks_file_with_a_batch_script_command_is_invalid_as_a_whole()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Tools, "uptime.exe"), Path.Combine(Scripts, "backup.cmd"));
        const string json = """
            {"hooks":[
              {"name":"uptime","description":"d","command":"uptime"},
              {"name":"backup","description":"d","command":"backup","args":["{label}"],"parameters":{"label":"l"}}
            ]}
            """;

        var error = Assert.Throws<HooksFileException>(() => HooksFile.Parse(json, resolver));

        Assert.Contains("'backup'", error.Message);
        Assert.Contains(".cmd/.bat", error.Message);
    }

    [Fact]
    public void A_hooks_file_with_native_or_missing_commands_stays_valid()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Tools, "uptime.exe"));
        const string json = """{"hooks":[{"name":"uptime","description":"d","command":"uptime"},{"name":"gone","description":"d","command":"gone"}]}""";

        Assert.Equal(2, HooksFile.Parse(json, resolver).Count);
    }

    [Fact]
    public void A_claude_cmd_shim_gets_an_actionable_message()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Scripts, "claude.cmd"));

        var problem = ClaudeCliRunner.ShellScriptProblem("claude", resolver);

        Assert.NotNull(problem);
        Assert.Contains("claudePath", problem);
        Assert.Contains("native", problem);
        Assert.Null(ClaudeCliRunner.ShellScriptProblem("claude", Resolver(isWindows: true, Path.Combine(Tools, "claude.exe"))));
    }

    [Fact]
    public async Task The_runner_refuses_a_claude_cmd_shim_without_starting_it()
    {
        var resolver = Resolver(isWindows: true, Path.Combine(Scripts, "claude.cmd"));
        var config = new AgentConfig("https://maiordomus.example.com", "mdt_test", "claude", null, null);
        var runner = new ClaudeCliRunner(config, Root, new HooksServerCommand("maiordomus-agent", ["mcp-hooks"]), resolver);

        var result = await runner.RunAsync(new ClaudeRunRequest("x\" & echo INJECTED & rem \"", null), TestContext.Current.CancellationToken);

        Assert.Equal(ClaudeRunStatus.Failed, result.Status);
        Assert.Contains("claudePath", result.Detail);
    }
}
