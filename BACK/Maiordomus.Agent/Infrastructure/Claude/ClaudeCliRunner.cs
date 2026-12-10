using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;
using Maiordomus.Agent.Infrastructure.Guard;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>
/// Starts the Claude CLI: program, arguments, working directory, extra environment, the prompt to write to its standard
/// input (then closed), and the filter every stdout line goes
/// through as it arrives (only the lines it accepts are captured, see <see cref="ProcessRunner.RunAsync"/>). A seam so tests
/// can play Claude.
/// </summary>
internal delegate Task<ProcessResult> ClaudeProcess(
    string claudePath,
    IReadOnlyList<string> arguments,
    string? workingDirectory,
    IReadOnlyDictionary<string, string> environment,
    string standardInput,
    Func<string, bool> stdoutLines,
    CancellationToken ct);

/// <summary>Runs the locally installed, already logged-in Claude Code CLI in headless mode.</summary>
/// <remarks>
/// Every run gets its own taint state and a PreToolUse guard (see <see cref="ToolGuard"/>), self-tested before Claude
/// starts. Its Claude session id is fixed up front (resumed, or assigned with <c>--session-id</c>), so the hooks server can
/// record the session as tainted the moment mail enters it, and this runner records it again after the run whatever the
/// outcome. A run that starts tainted is also restricted by <c>--allowedTools</c> to the read-only tools, so it stays
/// restricted even if the hook were not run. The reply of a tainted run is defanged before it leaves the machine.
/// </remarks>
internal sealed class ClaudeCliRunner(
    AgentConfig config,
    string configDirectory,
    HooksServerCommand hooksCommand,
    CommandResolver? resolver = null,
    TaintedSessions? taintedSessions = null,
    ClaudeProcess? process = null,
    Func<CancellationToken, Task<bool>>? guardSelfTest = null) : IClaudeRunner
{
    /// <summary>
    /// Cap on Claude's kept stdout, its <c>result</c> lines (characters, about 256 KiB of ASCII). A chat reply is far smaller;
    /// anything larger is a runaway run that would bloat memory and the reply frame, so the run is killed instead.
    /// </summary>
    public const int MaxOutputChars = 256 * 1024;

    public const string GuardUnavailable =
        "The prompt-injection guard did not pass its self-test (it must answer the probe with exit code 2), so Claude was not started.";

    private readonly TaintedSessions _tainted = taintedSessions ?? new TaintedSessions(Path.Combine(configDirectory, TaintedSessions.FileName));

    private readonly ClaudeProcess _process = process ?? ((path, args, cwd, environment, standardInput, stdoutLines, ct) =>
        ProcessRunner.RunAsync(path, args, cwd, timeout: null, ct, maxStdoutChars: MaxOutputChars, environment: environment,
            standardInput: standardInput, stdoutLines: stdoutLines));

    private readonly Func<CancellationToken, Task<bool>> _selfTest = guardSelfTest ?? (ct => GuardSettings.SelfTestAsync(hooksCommand, ct));

    public async Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken ct)
    {
        // Chat text goes to stdin, but a cmd.exe shim would still parse the command line (paths, ids, flags) as a shell does:
        // a batch file is never started.
        if (ShellScriptProblem(config.ClaudePath, resolver ?? CommandResolver.Current()) is { } problem)
        {
            return ClaudeRunResult.Failure(problem);
        }

        // Fixed before the run, so the hooks server can record exactly this session when mail enters it.
        var sessionId = request.ResumeSessionId ?? Guid.NewGuid().ToString();
        var startsTainted = request.ResumeSessionId is not null && (request.SessionTainted || _tainted.IsTainted(request.ResumeSessionId));

        var run = RunTaint.Create(tainted: startsTainted);
        ClaudeRunResult? result = null;
        bool tainted;
        try
        {
            result = await RunGuardedAsync(request, sessionId, startsTainted, run, ct);
        }
        finally
        {
            // Whatever happened (failure, oversized output, timeout, cancellation, exception), a run that saw mail leaves
            // its session tainted here too; the hooks server already recorded it when the mail content was released.
            tainted = run.Read() != TaintState.Clean;
            if (tainted)
            {
                request.Observer?.ReportTainted();
                RecordTaint(sessionId, result?.SessionId);
            }

            run.Delete();
        }

        return WithTaint(result, tainted);
    }

    /// <summary>A tainted run's result carries <see cref="ClaudeRunResult.Tainted"/> (reported to the server) and a defanged reply.</summary>
    public static ClaudeRunResult WithTaint(ClaudeRunResult result, bool tainted) =>
        !tainted ? result : (result.Status == ClaudeRunStatus.Succeeded && result.Text is { } text
            ? result with { Text = ReplyDefanger.Prepare(text), Tainted = true }
            : result with { Tainted = true });

    private async Task<ClaudeRunResult> RunGuardedAsync(ClaudeRunRequest request, string sessionId, bool startsTainted, RunTaint run, CancellationToken ct)
    {
        string settings;
        GuardLaunch guard;
        try
        {
            guard = GuardSettings.Launch(hooksCommand, run.Directory);
            settings = GuardSettings.Build(guard.CommandLine);
        }
        catch (InvalidOperationException ex)
        {
            // No guard, no run: never start Claude with mail tools and nothing to stop a tainted turn.
            return ClaudeRunResult.Failure(ex.Message);
        }

        if (!await _selfTest(ct))
        {
            return ClaudeRunResult.Failure(GuardUnavailable);
        }

        // The MCP config names the run's state; it lives only for one run in a private file (the token is not in it).
        var mcpConfigPath = Path.Combine(Path.GetTempPath(), $"maiordomus-mcp-{Guid.NewGuid():N}.json");
        try
        {
            var settingsPath = Path.Combine(run.Directory, "settings.json");
            PrivateFile.Write(settingsPath, settings);
            var json = McpConfigBuilder.Build(hooksCommand, configDirectory, run.Directory, sessionId);
            PrivateFile.Write(mcpConfigPath, json);

            var args = ClaudeArgumentBuilder.Build(new ClaudeRunArguments(
                request.ResumeSessionId, sessionId, mcpConfigPath, settingsPath, config.Model, startsTainted));
            // The guard's paths reach the hook through Claude's environment, never through its command line.
            // Tool uses are reported while Claude runs; only the result lines are kept for the reply.
            var lines = new ClaudeStreamLines(tool => request.Observer?.ReportToolUse(tool));
            // The chat text (and any context in front of it) goes on stdin, never on the command line.
            var output = await _process(config.ClaudePath, args, config.WorkingDirectory, guard.Environment, request.Prompt, lines.Accept, ct);
            if (output.OutputLimitExceeded)
            {
                return ClaudeRunResult.OutputTooLarge($"Claude printed more than {MaxOutputChars} characters; the run was killed.");
            }

            var parsed = ClaudeOutputParser.Parse(output.StandardOutput);
            if (parsed.Status is ClaudeRunStatus.Failed or ClaudeRunStatus.SessionNotFound)
            {
                // The missing-session message may come only on stderr (no result line, exit code 0). It means
                // something only when a session was resumed; any other run with it stays a plain failure. Stderr is
                // believed only when Claude printed no result line at all (only result lines are kept on stdout), so
                // the phrase echoed by a hook or tool in a run that did get going can never discard the session.
                var stderrSaysMissing = output.StandardOutput.Trim().Length == 0 && ClaudeOutputParser.IsSessionNotFound(output.StandardError);
                var sessionNotFound = request.ResumeSessionId is not null
                    && (parsed.Status == ClaudeRunStatus.SessionNotFound || stderrSaysMissing);
                var stderr = output.StandardError.Length > 500 ? output.StandardError[..500] : output.StandardError;
                return parsed with
                {
                    Status = sessionNotFound ? ClaudeRunStatus.SessionNotFound : ClaudeRunStatus.Failed,
                    Detail = $"{parsed.Detail} Exit code {output.ExitCode}. {stderr.Trim()}",
                };
            }

            return parsed;
        }
        finally
        {
            TryDelete(mcpConfigPath);
        }
    }

    private void RecordTaint(string sessionId, string? reportedSessionId)
    {
        foreach (var id in new[] { sessionId, reportedSessionId }.OfType<string>().Distinct())
        {
            try
            {
                _tainted.Add(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The server keeps its own flag (sent with the reply or error frame), and the hooks server recorded it already.
            }
        }
    }

    /// <summary>
    /// An actionable message when <paramref name="claudePath"/> resolves to a Windows <c>.cmd</c>/<c>.bat</c>
    /// shim (npm installs create <c>claude.cmd</c>), which the agent refuses to start; otherwise null.
    /// </summary>
    public static string? ShellScriptProblem(string claudePath, CommandResolver resolver) =>
        resolver.IsShellScript(claudePath, out var resolved)
            ? $"claudePath '{claudePath}' resolves to '{resolved ?? claudePath}', a .cmd/.bat shim such as the one npm installs. "
              + "Windows runs it through cmd.exe, which would interpret chat text as shell commands, so the agent refuses to start it. "
              + "Point claudePath at the native Claude Code executable: maiordomus-agent config set claudePath <full path to claude.exe>"
            : null;

    /// <summary>Runs <c>claude --version</c>; used for the hello frame and by <c>doctor</c>.</summary>
    public static async Task<string?> GetVersionAsync(string claudePath, CancellationToken ct)
    {
        try
        {
            var result = await ProcessRunner.RunAsync(claudePath, ["--version"], null, TimeSpan.FromSeconds(15), ct);
            return result is { ExitCode: 0, TimedOut: false } ? ClaudeOutputParser.ParseVersion(result.StandardOutput) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort; the file is in the temp directory and readable only by this user.
        }
    }
}
