using Maiordomus.Agent.Application;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Infrastructure.Workspace;

/// <summary>Runs git; a seam so tests check the exact arguments without starting a process.</summary>
internal interface IGitRunner
{
    Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken ct);
}

/// <summary>The real git, started without a shell (<see cref="ProcessRunner"/>, arguments as a list).</summary>
internal sealed class GitProcessRunner(string gitPath = "git") : IGitRunner
{
    public Task<ProcessResult> RunAsync(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken ct) =>
        ProcessRunner.RunAsync(gitPath, arguments, workingDirectory: null, timeout, ct, maxCapturedChars: 64 * 1024, environment: environment);
}

/// <summary>
/// Clones repositories the server asks for (<c>workspace_resolve</c> / <c>workspace_clone</c>) into this
/// machine's projects folder. The server only names the URL; where it goes is decided here, from the
/// local <c>projectsRoot</c> and <c>cloneLayout</c>, and never outside the projects root. A folder that already
/// exists and is not empty is never touched (<c>repo_exists</c>, with its path). git runs without a shell,
/// with prompts disabled (<c>GIT_TERMINAL_PROMPT=0</c>, and <c>GCM_INTERACTIVE=never</c> so Git Credential
/// Manager opens no sign-in window), so a private repository without credentials fails instead of hanging.
/// </summary>
internal sealed class WorkspaceCloner(string projectsRoot, string? cloneLayout, IGitRunner git, Action<string>? log = null, TimeSpan? timeout = null)
    : IWorkspaceCommands
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private static readonly IReadOnlyDictionary<string, string> GitEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
    };

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public async Task HandleAsync(WorkspaceCommandFrame command, IAgentConnection server, CancellationToken ct)
    {
        await server.SendAsync(await ExecuteAsync(command, ct), ct);
    }

    public async Task<BridgeResultFrame> ExecuteAsync(WorkspaceCommandFrame command, CancellationToken ct)
    {
        if (CloneLayout.Parse(command.Url) is not { } source || CloneLayout.Destination(source, projectsRoot, cloneLayout) is not { } destination)
        {
            return new BridgeResultFrame(command.Id, false, "invalid");
        }

        var taken = IsTaken(destination);
        if (command.Kind == WorkspaceCommandKind.Resolve)
        {
            return new BridgeResultFrame(command.Id, true, null, destination, Exists: taken);
        }

        if (taken)
        {
            return new BridgeResultFrame(command.Id, false, "repo_exists", destination);
        }

        ProcessResult result;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            log?.Invoke($"Cloning a repository from {source.Host} into {destination}.");
            // Neither argument can start with "-": the URL starts with https:// and the destination is absolute.
            result = await git.RunAsync(["clone", source.Url, destination], GitEnvironment, _timeout, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // git missing, a folder that cannot be created...: the server only learns that the clone failed.
            log?.Invoke($"Cloning failed: {ex.GetType().Name}: {ex.Message}");
            return new BridgeResultFrame(command.Id, false, "clone_failed", destination);
        }

        if (result.TimedOut)
        {
            return new BridgeResultFrame(command.Id, false, "timeout", destination);
        }

        if (result.ExitCode != 0)
        {
            log?.Invoke($"git clone failed with exit code {result.ExitCode}.");
            return new BridgeResultFrame(command.Id, false, "clone_failed", destination);
        }

        return new BridgeResultFrame(command.Id, true, null, destination);
    }

    private static bool IsTaken(string destination) =>
        File.Exists(destination) || (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any());
}
