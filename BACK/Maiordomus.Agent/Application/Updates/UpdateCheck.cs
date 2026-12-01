namespace Maiordomus.Agent.Application.Updates;

/// <summary>
/// What an update check learned: the running version and the newest one the server publishes, or null
/// when it could not be learned (server unreachable, no manifest, garbage version).
/// </summary>
internal sealed record UpdateCheckResult(string CurrentVersion, string? LatestVersion)
{
    public const string UpdateCommand = "maiordomus-agent update";

    public bool UpdateAvailable => SemanticVersion.IsNewer(LatestVersion, CurrentVersion);

    /// <summary>ASCII only: a Windows console on an OEM code page would garble an arrow.</summary>
    public string Notice => $"Update available: {CurrentVersion} -> {LatestVersion}. Run `{UpdateCommand}` to install it.";
}

/// <summary>Asks the server which agent version it publishes. Never throws: any failure is an unknown latest version.</summary>
internal interface IUpdateChecker
{
    /// <param name="force">Skip the cached answer and ask the server now.</param>
    Task<UpdateCheckResult> CheckAsync(bool force, CancellationToken ct);
}
