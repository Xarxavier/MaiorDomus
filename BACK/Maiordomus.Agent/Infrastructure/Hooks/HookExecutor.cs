namespace Maiordomus.Agent.Infrastructure.Hooks;

internal sealed record HookExecutionResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);

internal interface IHookExecutor
{
    Task<HookExecutionResult> ExecuteAsync(HookDefinition hook, IReadOnlyList<string> arguments, CancellationToken ct);
}

/// <summary>Caps hook output so a chatty command cannot flood Claude's context.</summary>
internal static class BoundedOutput
{
    public const int MaxChars = 16 * 1024;
    public const string TruncatedMarker = "\n[output truncated]";

    public static string Truncate(string output) =>
        output.Length <= MaxChars ? output : output[..MaxChars] + TruncatedMarker;
}

/// <summary>Runs a hook as a child process (no shell) with its own timeout.</summary>
internal sealed class ProcessHookExecutor : IHookExecutor
{
    public async Task<HookExecutionResult> ExecuteAsync(HookDefinition hook, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(hook.Command, arguments, null, hook.Timeout, ct, BoundedOutput.MaxChars);
        return new HookExecutionResult(
            result.ExitCode,
            BoundedOutput.Truncate(result.StandardOutput),
            BoundedOutput.Truncate(result.StandardError),
            result.TimedOut);
    }
}
