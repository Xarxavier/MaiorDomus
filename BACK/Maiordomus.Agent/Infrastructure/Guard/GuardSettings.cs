using System.Text.Json.Nodes;
using Maiordomus.Agent.Infrastructure.Claude;

namespace Maiordomus.Agent.Infrastructure.Guard;

/// <summary>
/// The per-run settings file passed to Claude with <c>--settings</c>: one PreToolUse hook, matching every tool, that runs
/// <c>maiordomus-agent guard</c> on the run's state (see <see cref="Launch(HooksServerCommand, string, bool)"/>). Settings from <c>--settings</c> are added to the user's own
/// (their hooks keep running too) and take precedence over them, so <c>disableAllHooks: false</c> here keeps a user setting
/// from switching the guard off.
/// </summary>
internal static class GuardSettings
{
    /// <summary>
    /// Seconds Claude waits for the guard. It answers in well under a second (one file check, no network); the margin is
    /// for a machine under load, because a hook that times out does not block the call.
    /// </summary>
    public const int HookTimeoutSeconds = 60;

    /// <summary>The tool name of the self-test probe; it is on no allowlist, so a working guard must deny it.</summary>
    public const string ProbeTool = "mcp__maiordomus__guard_self_test";

    /// <summary>The hook shell used on Windows. Claude Code honors the hook's <c>shell</c> field (verified with 2.1).</summary>
    public const string WindowsShell = "powershell";

    public static string Build(string guardCommandLine) => Build(guardCommandLine, OperatingSystem.IsWindows() ? WindowsShell : null);

    /// <param name="shell">The hook's <c>shell</c>; null leaves Claude's default (sh on Linux and macOS).</param>
    public static string Build(string guardCommandLine, string? shell)
    {
        var hook = new JsonObject
        {
            ["type"] = "command",
            ["command"] = guardCommandLine,
            ["timeout"] = HookTimeoutSeconds,
        };
        if (shell is not null)
        {
            hook["shell"] = shell;
        }

        var root = new JsonObject
        {
            ["disableAllHooks"] = false,
            ["hooks"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["matcher"] = "*",
                        ["hooks"] = new JsonArray { hook },
                    },
                },
            },
        };
        return root.ToJsonString();
    }

    /// <summary>Environment variables holding the guard's program and its leading arguments: <c>MAIORDOMUS_GUARD_0</c>, <c>_1</c>...</summary>
    public const string ProgramVariablePrefix = "MAIORDOMUS_GUARD_";

    /// <summary>The program and leading arguments of the guard: this executable, launched as the hooks server is (a framework-dependent install adds the dll).</summary>
    public static IReadOnlyList<string> Program(HooksServerCommand agent) =>
        [agent.Command, .. agent.Args.Take(agent.Args.Count - 1)]; // without the trailing "mcp-hooks" subcommand

    /// <summary>
    /// How Claude starts the guard for one run. The hook's command line holds no path at all: Claude Code quotes the command
    /// of a hook that blocks a call in its error text, which Claude may repeat in chat, and the install path and the run
    /// directory would reveal the user's account name. The paths travel as environment variables of the Claude process
    /// (hooks run with Claude's environment): the program in <see cref="ProgramVariablePrefix"/><c>N</c>, the run state in
    /// <see cref="RunTaint.EnvironmentVariable"/>, read by <c>guard</c> itself. Nothing in a path is ever parsed by a shell,
    /// so any character a path can hold is safe. A variable missing at run time, a guard that cannot start, crashes or
    /// answers anything but 0 all block (exit 2): Claude treats other exit codes as non-blocking errors.
    /// </summary>
    public static GuardLaunch Launch(HooksServerCommand agent, string stateDirectory, bool windows)
    {
        var program = Program(agent);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal) { [RunTaint.EnvironmentVariable] = stateDirectory };
        for (var i = 0; i < program.Count; i++)
        {
            environment[ProgramVariablePrefix + i] = program[i];
        }

        foreach (var value in environment.Values)
        {
            if (value.Length == 0 || value.Any(char.IsControl))
            {
                throw new InvalidOperationException("Cannot start the guard: its program or run directory path is empty or contains a control character.");
            }
        }

        var names = Enumerable.Range(0, program.Count).Select(i => ProgramVariablePrefix + i).ToList();
        var commandLine = windows
            ? $"if (-not $env:{names[0]} -or -not $env:{RunTaint.EnvironmentVariable}) {{ exit 2 }}; "
              + $"try {{ & {string.Join(' ', names.Select(n => "$env:" + n))} 'guard' }} catch {{ exit 2 }}; "
              + "if ($LASTEXITCODE -ne 0) { exit 2 }; exit 0"
            : $"[ -n \"${names[0]}\" ] && [ -n \"${RunTaint.EnvironmentVariable}\" ] || exit 2; "
              + $"{string.Join(' ', names.Select(n => $"\"${n}\""))} guard || exit 2";
        return new GuardLaunch(commandLine, environment);
    }

    public static GuardLaunch Launch(HooksServerCommand agent, string stateDirectory) => Launch(agent, stateDirectory, OperatingSystem.IsWindows());

    /// <summary>
    /// Runs the guard exactly as Claude would, through the hook's shell with the run's environment, on a tainted probe state
    /// with a tool that must be denied, and returns true only when it answers with the blocking exit code. On Windows the hook
    /// shell is PowerShell, which Claude may resolve to Windows PowerShell or to PowerShell 7 (<c>pwsh</c>): every one
    /// installed must pass. A guard that cannot start, crashes or times out would be ignored by Claude (only exit code 2
    /// blocks), so a run must not start unless this passes.
    /// </summary>
    public static async Task<bool> SelfTestAsync(HooksServerCommand agent, CancellationToken ct)
    {
        var probe = RunTaint.Create(tainted: true);
        try
        {
            var windows = OperatingSystem.IsWindows();
            var launch = Launch(agent, probe.Directory, windows);
            var shells = windows ? WindowsShells() : [["/bin/sh", "-c"]];
            foreach (var shell in shells)
            {
                var result = await ProcessRunner.RunAsync(
                    shell[0], [.. shell.Skip(1), launch.CommandLine], workingDirectory: null, TimeSpan.FromSeconds(30), ct,
                    maxCapturedChars: 4096, environment: launch.Environment,
                    standardInput: """{"hook_event_name":"PreToolUse","tool_name":""" + "\"" + ProbeTool + "\",\"tool_input\":{}}");
                // The reason on stderr proves the guard itself answered, not the wrapper's own "exit 2".
                if (result is not { TimedOut: false, ExitCode: 2 } || !result.StandardError.Contains(ToolGuard.TaintedReason, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or ShellScriptCommandException)
        {
            return false;
        }
        finally
        {
            probe.Delete();
        }
    }

    /// <summary>Windows PowerShell (always there) and PowerShell 7 when installed.</summary>
    private static List<string[]> WindowsShells()
    {
        var shells = new List<string[]> { new[] { "powershell.exe", "-NoProfile", "-NonInteractive", "-Command" } };
        if (CommandResolver.Current().Resolve("pwsh") is { } pwsh)
        {
            shells.Add([pwsh, "-NoProfile", "-NonInteractive", "-Command"]);
        }

        return shells;
    }
}

/// <summary>The hook's command line (no paths in it) and the environment variables the Claude process must carry for it.</summary>
internal sealed record GuardLaunch(string CommandLine, IReadOnlyDictionary<string, string> Environment);
