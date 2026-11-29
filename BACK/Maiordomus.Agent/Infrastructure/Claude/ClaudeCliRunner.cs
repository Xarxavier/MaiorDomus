using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>Runs the locally installed, already logged-in Claude Code CLI in headless mode.</summary>
internal sealed class ClaudeCliRunner(
    AgentConfig config,
    string configDirectory,
    HooksServerCommand hooksCommand,
    CommandResolver? resolver = null) : IClaudeRunner
{
    /// <summary>
    /// Cap on Claude's stdout (characters, about 256 KiB of ASCII). A chat reply is far smaller; anything
    /// larger is a runaway run that would bloat memory and the reply frame, so the run is killed instead.
    /// </summary>
    public const int MaxOutputChars = 256 * 1024;

    public async Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken ct)
    {
        // Chat text is a process argument, so a cmd.exe shim would let a message inject shell commands.
        if (ShellScriptProblem(config.ClaudePath, resolver ?? CommandResolver.Current()) is { } problem)
        {
            return ClaudeRunResult.Failure(problem);
        }

        // The MCP config carries the personal token, so it lives only for one run in a private file.
        var mcpConfigPath = Path.Combine(Path.GetTempPath(), $"maiordomus-mcp-{Guid.NewGuid():N}.json");
        try
        {
            var json = McpConfigBuilder.Build(AgentEndpoints.Mcp(config.ServerUrl!), config.Token!, hooksCommand, configDirectory);
            PrivateFile.Write(mcpConfigPath, json);

            var args = ClaudeArgumentBuilder.Build(request.Prompt, request.ResumeSessionId, mcpConfigPath, config.Model);
            var result = await ProcessRunner.RunAsync(config.ClaudePath, args, config.WorkingDirectory, timeout: null, ct, maxStdoutChars: MaxOutputChars);
            if (result.OutputLimitExceeded)
            {
                return ClaudeRunResult.OutputTooLarge($"Claude printed more than {MaxOutputChars} characters; the run was killed.");
            }

            var parsed = ClaudeOutputParser.Parse(result.StandardOutput);
            if (parsed.Status == ClaudeRunStatus.Failed)
            {
                var stderr = result.StandardError.Length > 500 ? result.StandardError[..500] : result.StandardError;
                return parsed with { Detail = $"{parsed.Detail} Exit code {result.ExitCode}. {stderr.Trim()}" };
            }

            return parsed;
        }
        finally
        {
            TryDelete(mcpConfigPath);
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
