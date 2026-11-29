namespace Maiordomus.Agent.Infrastructure;

/// <summary>
/// Folder paths the agent accepts from the server or the configuration, checked before any file system
/// call: fully qualified for this machine, no control characters, and never starting with two separators.
/// That last rule refuses UNC shares (<c>\\host\share</c>, <c>//host/share</c>), whose mere lookup
/// (<see cref="Directory.Exists(string)"/>) opens a network connection that can leak the user's Windows
/// credentials, and device or namespace paths (<c>\\?\</c>, <c>\\.\</c>), which skip path normalization.
/// </summary>
internal static class LocalPaths
{
    public static bool IsLocalAbsolute(string? path) =>
        !string.IsNullOrEmpty(path) && !path.Any(char.IsControl) && Path.IsPathFullyQualified(path)
        && !(path.Length >= 2 && IsSeparator(path[0]) && IsSeparator(path[1]));

    private static bool IsSeparator(char c) => c is '/' or '\\';
}
