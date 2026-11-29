using Maiordomus.Agent.Application;
using Maiordomus.Agent.Infrastructure.Config;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Infrastructure.Claude;

/// <summary>Runs the locally installed, already logged-in Claude Code CLI in headless mode.</summary>
internal sealed class ClaudeCliRunner(AgentConfig config, string configDirectory, HooksServerCommand hooksCommand) : IClaudeRunner
{
    public async Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken ct)
    {
        // The MCP config carries the personal token, so it lives only for one run in a private file.
        var mcpConfigPath = Path.Combine(Path.GetTempPath(), $"maiordomus-mcp-{Guid.NewGuid():N}.json");
        try
        {
            var json = McpConfigBuilder.Build(AgentEndpoints.Mcp(config.ServerUrl!), config.Token!, hooksCommand, configDirectory);
            PrivateFile.Write(mcpConfigPath, json);

            var args = ClaudeArgumentBuilder.Build(request.Prompt, request.ResumeSessionId, mcpConfigPath, config.Model);
            var result = await ProcessRunner.RunAsync(config.ClaudePath, args, config.WorkingDirectory, timeout: null, ct);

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
