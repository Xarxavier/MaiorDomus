using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Tests.Infrastructure.Guard;

public sealed class RunGuardPlumbingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "maiordomus-guard-tests-" + Guid.NewGuid().ToString("N"));

    public RunGuardPlumbingTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_run_starts_clean_or_tainted_and_its_marker_is_written_to_disk()
    {
        var clean = RunTaint.Create(tainted: false);
        var tainted = RunTaint.Create(tainted: true);
        try
        {
            Assert.Equal(TaintState.Clean, clean.Read());
            Assert.Equal(TaintState.Tainted, tainted.Read());

            clean.MarkTainted("mail_read returned email content");

            Assert.Equal(TaintState.Tainted, new RunTaint(clean.Directory).Read());
            Assert.StartsWith(RunTaint.DirectoryPrefix, Path.GetFileName(clean.Directory));
        }
        finally
        {
            clean.Delete();
            tainted.Delete();
        }

        Assert.Equal(TaintState.Unknown, clean.Read());
    }

    [Fact]
    public void Marking_a_vanished_run_throws_so_no_content_is_released()
    {
        var run = new RunTaint(Path.Combine(_directory, "gone"));

        Assert.Throws<IOException>(() => run.MarkTainted("x"));
        Assert.Equal(TaintState.Unknown, run.Read());
    }

    [Fact]
    public void The_hooks_server_finds_its_run_through_the_environment()
    {
        Assert.Equal("dir", RunTaint.FromEnvironment(name => name == RunTaint.EnvironmentVariable ? "dir" : null)!.Directory);
        Assert.Null(RunTaint.FromEnvironment(_ => null));
        Assert.Null(RunTaint.FromEnvironment(_ => ""));
    }

    [Fact]
    public void The_settings_register_one_pre_tool_use_hook_for_every_tool_and_keep_hooks_enabled()
    {
        var json = GuardSettings.Build("\"agent\" \"guard\"");

        var root = JsonDocument.Parse(json).RootElement;
        Assert.False(root.GetProperty("disableAllHooks").GetBoolean());
        var entry = Assert.Single(root.GetProperty("hooks").GetProperty("PreToolUse").EnumerateArray());
        Assert.Equal("*", entry.GetProperty("matcher").GetString());
        var hook = Assert.Single(entry.GetProperty("hooks").EnumerateArray());
        Assert.Equal("command", hook.GetProperty("type").GetString());
        Assert.Equal("\"agent\" \"guard\"", hook.GetProperty("command").GetString());
        Assert.Equal(GuardSettings.HookTimeoutSeconds, hook.GetProperty("timeout").GetInt32());
    }

    [Fact]
    public void The_windows_hook_names_its_shell_and_elsewhere_the_default_is_kept()
    {
        var windows = JsonDocument.Parse(GuardSettings.Build("cmd", GuardSettings.WindowsShell)).RootElement;
        var unix = JsonDocument.Parse(GuardSettings.Build("cmd", shell: null)).RootElement;

        Assert.Equal("powershell", windows.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0].GetProperty("shell").GetString());
        Assert.False(unix.GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0].TryGetProperty("shell", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_hook_command_names_no_path_and_the_paths_travel_in_the_environment(bool windows)
    {
        const string program = @"C:\Program Files\O'Brien ‘x’ $y %z% `w !v\maiordomus-agent.exe";
        const string state = @"C:\Temp\O'Brien\maiordomus-run-1";

        var launch = GuardSettings.Launch(new HooksServerCommand(program, ["mcp-hooks"]), state, windows);

        Assert.DoesNotContain("Program Files", launch.CommandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("maiordomus-run", launch.CommandLine, StringComparison.Ordinal);
        Assert.Equal(program, launch.Environment[GuardSettings.ProgramVariablePrefix + "0"]);
        Assert.Equal(state, launch.Environment[RunTaint.EnvironmentVariable]);
        Assert.Equal(
            windows
                ? "if (-not $env:MAIORDOMUS_GUARD_0 -or -not $env:MAIORDOMUS_RUN_STATE) { exit 2 }; try { & $env:MAIORDOMUS_GUARD_0 'guard' } catch { exit 2 }; if ($LASTEXITCODE -ne 0) { exit 2 }; exit 0"
                : "[ -n \"$MAIORDOMUS_GUARD_0\" ] && [ -n \"$MAIORDOMUS_RUN_STATE\" ] || exit 2; \"$MAIORDOMUS_GUARD_0\" guard || exit 2",
            launch.CommandLine);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("fails")]
    public async Task On_windows_a_guard_that_cannot_start_or_fails_blocks(string kind)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "PowerShell hook wrapper");
        var program = kind == "missing"
            ? Path.Combine(Path.GetTempPath(), "no-such-guard-" + Guid.NewGuid().ToString("N") + ".exe")
            : Path.Combine(Environment.SystemDirectory, "where.exe"); // "where guard" finds nothing: exit 1
        var launch = GuardSettings.Launch(new HooksServerCommand(program, ["mcp-hooks"]), Path.GetTempPath(), windows: true);

        var result = await Maiordomus.Agent.Infrastructure.ProcessRunner.RunAsync(
            "powershell.exe", ["-NoProfile", "-NonInteractive", "-Command", launch.CommandLine], null, TimeSpan.FromSeconds(60),
            TestContext.Current.CancellationToken, environment: launch.Environment, standardInput: "{}");

        Assert.Equal(2, result.ExitCode);
    }

    [Fact]
    public void A_framework_dependent_launch_passes_the_dll_as_a_second_variable()
    {
        var launch = GuardSettings.Launch(new HooksServerCommand("/usr/bin/dotnet", ["/opt/agent/maiordomus-agent.dll", "mcp-hooks"]), "/tmp/run", windows: false);

        Assert.Equal("/usr/bin/dotnet", launch.Environment["MAIORDOMUS_GUARD_0"]);
        Assert.Equal("/opt/agent/maiordomus-agent.dll", launch.Environment["MAIORDOMUS_GUARD_1"]);
        Assert.EndsWith("; \"$MAIORDOMUS_GUARD_0\" \"$MAIORDOMUS_GUARD_1\" guard || exit 2", launch.CommandLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Control_characters_or_an_empty_path_refuse_to_build_a_guard()
    {
        Assert.Throws<InvalidOperationException>(() => GuardSettings.Launch(new HooksServerCommand("C:\\a\nb\\agent.exe", ["mcp-hooks"]), "C:\\run", windows: true));
        Assert.Throws<InvalidOperationException>(() => GuardSettings.Launch(new HooksServerCommand("agent", ["mcp-hooks"]), "", windows: false));
    }

    [Fact]
    public void The_run_passes_its_state_and_session_to_the_hooks_server()
    {
        var json = McpConfigBuilder.Build(new HooksServerCommand("maiordomus-agent", ["mcp-hooks"]), "cfg", "run-dir", "session-1");

        var env = JsonDocument.Parse(json).RootElement.GetProperty("mcpServers").GetProperty("hooks").GetProperty("env");
        Assert.Equal("run-dir", env.GetProperty(RunTaint.EnvironmentVariable).GetString());
        Assert.Equal("session-1", env.GetProperty(RunTaint.SessionVariable).GetString());
        Assert.Equal("cfg", env.GetProperty("MAIORDOMUS_AGENT_CONFIG_DIR").GetString());
    }

    [Fact]
    public void The_recorder_writes_the_run_marker_and_the_persistent_session_record()
    {
        var run = RunTaint.Create(tainted: false);
        var sessions = new TaintedSessions(Path.Combine(_directory, TaintedSessions.FileName));
        try
        {
            var recorder = TaintRecorder.FromEnvironment(
                name => name == RunTaint.EnvironmentVariable ? run.Directory : name == RunTaint.SessionVariable ? "session-7" : null, sessions)!;

            recorder.Record("mail_read returned email content");

            Assert.Equal(TaintState.Tainted, recorder.State());
            Assert.True(sessions.IsTainted("session-7"));
            Assert.Null(TaintRecorder.FromEnvironment(_ => null, sessions));
        }
        finally
        {
            run.Delete();
        }
    }

    [Fact]
    public void Tainted_sessions_are_remembered_and_never_evicted()
    {
        var sessions = new TaintedSessions(Path.Combine(_directory, TaintedSessions.FileName));

        Assert.False(sessions.IsTainted("s-1"));
        Assert.False(sessions.IsTainted(null));
        sessions.Add("s-1");
        for (var i = 0; i < 1500; i++)
        {
            sessions.Add($"other-{i}");
        }

        Assert.True(sessions.IsTainted("s-1"));
        Assert.True(sessions.IsTainted("other-1499"));
        Assert.False(sessions.IsTainted("s-2"));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("null")]
    [InlineData("[\"a\", null]")]
    public void An_unreadable_store_taints_every_session_refuses_to_record_and_is_not_overwritten(string content)
    {
        var sessions = new TaintedSessions(Path.Combine(_directory, TaintedSessions.FileName));
        File.WriteAllText(sessions.Path, content);

        Assert.True(sessions.IsTainted("never-seen"));
        Assert.Throws<IOException>(() => sessions.Add("s-3"));
        Assert.Equal(content, File.ReadAllText(sessions.Path));
    }

    [Fact]
    public void The_guard_leaves_a_heartbeat_in_its_run()
    {
        var run = RunTaint.Create(tainted: false);
        try
        {
            Assert.False(run.GuardHasRun());

            Maiordomus.Agent.Cli.GuardCommand.Run(["--state", run.Directory], new StringReader("""{"tool_name":"x"}"""), TextWriter.Null);

            Assert.True(run.GuardHasRun());
        }
        finally
        {
            run.Delete();
        }
    }

    [Fact]
    public async Task Concurrent_writers_from_several_stores_lose_no_session()
    {
        var path = Path.Combine(_directory, TaintedSessions.FileName);

        // Separate instances, like the agent and several hooks servers, all writing at once.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(() =>
        {
            var store = new TaintedSessions(path);
            for (var i = 0; i < 25; i++)
            {
                store.Add($"w{writer}-{i}");
            }
        }, TestContext.Current.CancellationToken)));

        var reader = new TaintedSessions(path);
        Assert.All(Enumerable.Range(0, 8).SelectMany(w => Enumerable.Range(0, 25).Select(i => $"w{w}-{i}")), id => Assert.True(reader.IsTainted(id), id));
        Assert.Equal(200, JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path))!.Count);
    }
}
