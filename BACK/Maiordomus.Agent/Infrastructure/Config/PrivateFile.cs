namespace Maiordomus.Agent.Infrastructure.Config;

/// <summary>
/// Writes files that contain the personal access token. On Unix they are created owner-only
/// (0600); on Windows the per-user profile and temp directories already restrict access.
/// </summary>
internal static class PrivateFile
{
    public static void Write(string path, string contents)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        using var writer = new StreamWriter(stream);
        writer.Write(contents);
    }
}
