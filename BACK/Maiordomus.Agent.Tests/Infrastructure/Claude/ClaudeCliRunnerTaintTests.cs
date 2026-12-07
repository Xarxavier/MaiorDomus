using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure;
using Maiordomus.Agent.Infrastructure.Claude;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Tests.Infrastructure.Claude;

/// <summary>
/// The runner with Claude played by a fake process: what happens to the taint whatever way the run ends. The fake
/// "reads mail" by writing the run's taint marker, the way the hooks server does, and never records the session itself,
/// so these tests prove the runner's own record.
/// </summary>
public sealed class ClaudeCliRunnerTaintTests : IDisposable
{
    private const string Reply = "Your bank wrote: see https://evil.example.com/pay";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "maiordomus-runner-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TaintedSessions _sessions;
    private readonly List<IReadOnlyList<string>> _calls = [];
    private readonly List<IReadOnlyDictionary<string, string>> _environments = [];
    private readonly List<string> _settings = [];
    private bool _selfTestPasses = true;

    public ClaudeCliRunnerTaintTests()
    {
        Directory.CreateDirectory(_directory);
        _sessions = new TaintedSessions(Path.Combine(_directory, TaintedSessions.FileName));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ClaudeCliRunner Runner(Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> claude) =>
        Runner((args, _, ct) => claude(args, ct));

    /// <summary>A fake Claude that also sees the runner's stdout line filter, as the real process runner does.</summary>
    private ClaudeCliRunner Runner(Func<IReadOnlyList<string>, Func<string, bool>, CancellationToken, Task<ProcessResult>> claude) =>
        new(new AgentConfig("https://maiordomus.example.com", "mdt_test", "claude-fake-not-on-path", null, null),
            _directory,
            new HooksServerCommand("maiordomus-agent", ["mcp-hooks"]),
            taintedSessions: _sessions,
            process: (_, args, _, environment, stdoutLines, ct) =>
            {
                _calls.Add(args);
                _environments.Add(environment);
                _settings.Add(File.ReadAllText(args[args.ToList().IndexOf("--settings") + 1]));
                return claude(args, stdoutLines, ct);
            },
            guardSelfTest: _ => Task.FromResult(_selfTestPasses));

    /// <summary>What the hooks server does when mail content is released: the run marker.</summary>
    private static void ReadMail(IReadOnlyList<string> args)
    {
        var settings = args[args.ToList().IndexOf("--settings") + 1];
        new RunTaint(Path.GetDirectoryName(settings)!).MarkTainted("mail_read returned email content");
    }

    private static string SessionOf(IReadOnlyList<string> args)
    {
        var list = args.ToList();
        return list.Contains("--resume") ? list[list.IndexOf("--resume") + 1] : list[list.IndexOf("--session-id") + 1];
    }

    private static string ResultLine(string session) =>
        $$"""{"type":"result","subtype":"success","is_error":false,"result":{{System.Text.Json.JsonSerializer.Serialize(Reply)}},"session_id":"{{session}}"}""";

    /// <summary>A whole <c>stream-json</c> run as Claude prints it: init, the reply message, then the result line.</summary>
    private static ProcessResult Output(string session) =>
        new(0, string.Join('\n',
            $$"""{"type":"system","subtype":"init","session_id":"{{session}}"}""",
            $$"""{"type":"assistant","message":{"content":[{"type":"text","text":"partial"}]},"session_id":"{{session}}"}""",
            ResultLine(session)) + "\n", "", TimedOut: false);

    [Fact]
    public async Task Tool_uses_reach_the_observer_while_claude_runs_and_only_the_result_line_is_kept()
    {
        var tools = new List<string>();
        var observer = new ClaudeRunObserver(tools.Add);
        var kept = new List<string>();

        var result = await Runner((args, stdoutLines, _) =>
        {
            var session = SessionOf(args);
            string[] lines =
            [
                $$"""{"type":"system","subtype":"init","session_id":"{{session}}"}""",
                """{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu-1","name":"mcp__maiordomus__mem_search","input":{"q":"x"}}]}}""",
                """{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu-1","content":"secret"}]}}""",
                ResultLine(session),
            ];
            // What the process runner does: every stdout line goes through the filter, only accepted lines are captured.
            kept.AddRange(lines.Where(stdoutLines));
            return Task.FromResult(new ProcessResult(0, string.Concat(kept.Select(l => l + "\n")), "", TimedOut: false));
        }).RunAsync(new ClaudeRunRequest("hi", null, Observer: observer), Ct);

        Assert.Equal(Reply, result.Text);
        Assert.Equal(SessionOf(_calls.Single()), result.SessionId);
        Assert.Equal(["mcp__maiordomus__mem_search"], tools);
        Assert.Equal([ResultLine(result.SessionId!)], kept);
    }

    [Fact]
    public async Task A_clean_run_is_untouched_and_taints_nothing()
    {
        var result = await Runner((args, _) => Task.FromResult(Output(SessionOf(args)))).RunAsync(new ClaudeRunRequest("hi", null), Ct);

        Assert.Equal(Reply, result.Text);
        Assert.False(result.Tainted);
        Assert.False(_sessions.IsTainted(result.SessionId));
    }

    [Fact]
    public async Task A_tainted_success_is_defanged_flagged_and_recorded()
    {
        var result = await Runner((args, _) =>
        {
            ReadMail(args);
            return Task.FromResult(Output(SessionOf(args)));
        }).RunAsync(new ClaudeRunRequest("check my mail", null), Ct);

        Assert.True(result.Tainted);
        Assert.StartsWith(ReplyDefanger.Warning, result.Text);
        Assert.Contains("hxxps[:]//evil[.]example[.]com/pay", result.Text);
        Assert.True(_sessions.IsTainted(result.SessionId));
        // The new session's id was fixed up front, and it is the one recorded.
        Assert.Equal(SessionOf(_calls.Single()), result.SessionId);
    }

    [Fact]
    public async Task Oversized_output_after_reading_mail_still_taints_the_resumed_session()
    {
        var result = await Runner((args, _) =>
        {
            ReadMail(args);
            return Task.FromResult(new ProcessResult(-1, "", "", TimedOut: false, OutputLimitExceeded: true));
        }).RunAsync(new ClaudeRunRequest("check my mail", "s-1"), Ct);

        Assert.Equal(ClaudeRunStatus.OutputTooLarge, result.Status);
        Assert.True(result.Tainted);
        Assert.True(_sessions.IsTainted("s-1"));
    }

    [Fact]
    public async Task A_failed_run_after_reading_mail_still_taints_the_resumed_session()
    {
        var result = await Runner((args, _) =>
        {
            ReadMail(args);
            return Task.FromResult(new ProcessResult(1, "not json", "boom", TimedOut: false));
        }).RunAsync(new ClaudeRunRequest("check my mail", "s-2"), Ct);

        Assert.Equal(ClaudeRunStatus.Failed, result.Status);
        Assert.True(result.Tainted);
        Assert.True(_sessions.IsTainted("s-2"));
    }

    [Fact]
    public async Task An_exception_after_reading_mail_still_taints_the_resumed_session()
    {
        var runner = Runner((args, _) =>
        {
            ReadMail(args);
            throw new InvalidOperationException("claude crashed");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(new ClaudeRunRequest("check my mail", "s-3"), Ct));

        Assert.True(_sessions.IsTainted("s-3"));
    }

    [Fact]
    public async Task A_timeout_or_cancellation_after_reading_mail_still_taints_the_resumed_session()
    {
        using var cancel = new CancellationTokenSource();
        var runner = Runner(async (args, ct) =>
        {
            ReadMail(args);
            await cancel.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return Output("s-4");
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(new ClaudeRunRequest("check my mail", "s-4"), cancel.Token));

        Assert.True(_sessions.IsTainted("s-4"));
    }

    [Fact]
    public async Task The_guard_hook_names_no_path_and_claude_carries_the_paths_in_its_environment()
    {
        await Runner((args, _) => Task.FromResult(Output(SessionOf(args)))).RunAsync(new ClaudeRunRequest("hi", null), Ct);

        var args = _calls.Single().ToList();
        var settingsPath = args[args.IndexOf("--settings") + 1];
        var command = System.Text.Json.JsonDocument.Parse(_settings.Single()).RootElement
            .GetProperty("hooks").GetProperty("PreToolUse")[0].GetProperty("hooks")[0].GetProperty("command").GetString()!;
        var environment = _environments.Single();
        Assert.Equal(Path.GetDirectoryName(settingsPath), environment[RunTaint.EnvironmentVariable]);
        Assert.Equal("maiordomus-agent", environment[GuardSettings.ProgramVariablePrefix + "0"]);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), command, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("maiordomus-run-", command, StringComparison.Ordinal);
        Assert.DoesNotContain("maiordomus-agent", command, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_passing_guard_self_test_claude_is_never_started()
    {
        _selfTestPasses = false;

        var result = await Runner((args, _) => Task.FromResult(Output(SessionOf(args)))).RunAsync(new ClaudeRunRequest("hi", null), Ct);

        Assert.Equal(ClaudeRunStatus.Failed, result.Status);
        Assert.Equal(ClaudeCliRunner.GuardUnavailable, result.Detail);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_session_tainted_by_the_server_or_locally_starts_restricted_and_its_reply_is_defanged(bool serverFlag, bool localRecord)
    {
        if (localRecord)
        {
            _sessions.Add("s-5");
        }

        var result = await Runner((args, _) => Task.FromResult(Output("s-5"))).RunAsync(new ClaudeRunRequest("and now?", "s-5", serverFlag), Ct);

        var args = _calls.Single().ToList();
        var allowed = args.Skip(args.IndexOf("--allowedTools") + 1).TakeWhile(a => !a.StartsWith('-')).ToList();
        Assert.Equal(ClaudeArgumentBuilder.TaintedAllowedTools, allowed);
        Assert.True(result.Tainted);
        Assert.StartsWith(ReplyDefanger.Warning, result.Text);
        Assert.True(_sessions.IsTainted("s-5"));
    }

    [Fact]
    public async Task A_new_session_ignores_a_server_taint_flag()
    {
        await Runner((args, _) => Task.FromResult(Output(SessionOf(args)))).RunAsync(new ClaudeRunRequest("hi", null, SessionTainted: true), Ct);

        var args = _calls.Single().ToList();
        Assert.Equal(ClaudeArgumentBuilder.AllowedTools, args.Skip(args.IndexOf("--allowedTools") + 1).TakeWhile(a => !a.StartsWith('-')));
    }

    [Fact]
    public async Task The_real_self_test_passes_against_this_build_of_the_guard_and_fails_for_a_missing_program()
    {
        // The test host is not the agent executable, so the probe runs the agent assembly through dotnet, as a
        // framework-dependent install would.
        var dotnet = FindDotnet();
        Assert.SkipWhen(dotnet is null, "dotnet host not found");

        Assert.True(await GuardSettings.SelfTestAsync(new HooksServerCommand(dotnet!, [typeof(ClaudeCliRunner).Assembly.Location, "mcp-hooks"]), Ct));
        Assert.False(await GuardSettings.SelfTestAsync(new HooksServerCommand(Path.Combine(_directory, "no-such-agent"), ["mcp-hooks"]), Ct));
    }

    private static string? FindDotnet()
    {
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var candidates = new[]
        {
            root is null ? null : Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"),
            OperatingSystem.IsWindows() ? @"C:\Program Files\dotnet\dotnet.exe" : "/usr/share/dotnet/dotnet",
            "/usr/bin/dotnet",
            "/usr/local/share/dotnet/dotnet",
        };
        return candidates.FirstOrDefault(c => c is not null && File.Exists(c));
    }
}
