namespace Maiordomus.Agent.Infrastructure;

/// <summary>
/// The operating-system facts command resolution depends on, injected so the rules can be tested on
/// any OS. <see cref="SearchDirectories"/> is the ordered list of folders a bare command name is
/// looked up in.
/// </summary>
internal sealed record CommandEnvironment(
    bool IsWindows,
    string CurrentDirectory,
    IReadOnlyList<string> SearchDirectories,
    IReadOnlyList<string> ExecutableExtensions,
    Func<string, bool> FileExists)
{
    /// <summary>The environment of this process.</summary>
    public static CommandEnvironment Current()
    {
        var isWindows = OperatingSystem.IsWindows();
        var path = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var directories = new List<string>();
        if (isWindows)
        {
            // CreateProcess looks in the application folder, the current folder and the system folders
            // before PATH; a batch script planted in any of them would be found first.
            directories.Add(AppContext.BaseDirectory);
            directories.Add(Environment.CurrentDirectory);
            directories.Add(Environment.SystemDirectory);
            directories.Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        }

        directories.AddRange(path);
        var extensions = isWindows
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        return new CommandEnvironment(isWindows, Environment.CurrentDirectory, directories.Where(d => d.Length > 0).ToList(), extensions, File.Exists);
    }
}

/// <summary>
/// Resolves a command to the file the OS would start and refuses Windows batch scripts.
/// On Windows, starting a <c>.cmd</c> or <c>.bat</c> file — even with <c>UseShellExecute = false</c>
/// and <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/> — runs it through
/// <c>cmd.exe</c>, which re-parses the whole command line: a quoted argument such as
/// <c>x" &amp; other-command &amp; rem "</c> runs <c>other-command</c>. Argument quoting cannot make
/// that safe, so such commands are never started.
/// </summary>
internal sealed class CommandResolver(CommandEnvironment environment)
{
    private static readonly string[] ShellScriptExtensions = [".cmd", ".bat"];

    public static CommandResolver Current() => new(CommandEnvironment.Current());

    /// <summary>
    /// The full path the command resolves to, or null when it is not found (starting it would then
    /// fail). A name with a folder part is taken relative to the current folder; a bare name is
    /// searched in <see cref="CommandEnvironment.SearchDirectories"/>, trying the executable
    /// extensions on Windows the way the shell does.
    /// </summary>
    public string? Resolve(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        if (HasDirectory(command))
        {
            return Candidates(Path.GetFullPath(command, environment.CurrentDirectory)).FirstOrDefault(environment.FileExists);
        }

        return environment.SearchDirectories
            .SelectMany(directory => Candidates(Path.Combine(directory, command)))
            .FirstOrDefault(environment.FileExists);
    }

    /// <summary>True when starting <paramref name="command"/> would go through <c>cmd.exe</c>.</summary>
    public bool IsShellScript(string command, out string? resolved)
    {
        resolved = Resolve(command);
        return environment.IsWindows && (IsShellScriptPath(command) || (resolved is not null && IsShellScriptPath(resolved)));
    }

    /// <summary>
    /// The file to hand to the process API: the resolved full path, so what is started is exactly what
    /// was checked, or the command unchanged when it cannot be resolved (the start then fails).
    /// </summary>
    /// <exception cref="ShellScriptCommandException">The command is a Windows batch script.</exception>
    public string ResolveForStart(string command)
    {
        if (IsShellScript(command, out var resolved))
        {
            throw new ShellScriptCommandException(command, resolved ?? command);
        }

        return resolved ?? command;
    }

    private IEnumerable<string> Candidates(string path)
    {
        if (!environment.IsWindows)
        {
            yield return path;
            yield break;
        }

        // Like the shell: a name that already has an extension is tried as is, then with each PATHEXT entry.
        if (Path.HasExtension(path))
        {
            yield return path;
        }

        foreach (var extension in environment.ExecutableExtensions)
        {
            yield return path + extension;
        }
    }

    private bool HasDirectory(string command) =>
        command.Contains('/') || (environment.IsWindows && (command.Contains('\\') || command.Contains(':')));

    private static bool IsShellScriptPath(string path) =>
        ShellScriptExtensions.Contains(Path.GetExtension(path.TrimEnd(' ', '.')), StringComparer.OrdinalIgnoreCase);
}

/// <summary>Refusal to start a Windows batch script; derives from <see cref="InvalidOperationException"/> like other start failures.</summary>
internal sealed class ShellScriptCommandException(string command, string resolvedPath)
    : InvalidOperationException(
        $"'{command}' resolves to '{resolvedPath}', a .cmd/.bat script. Windows runs those through cmd.exe, which "
        + "would interpret its arguments as shell syntax, so it is never started. Use a native executable instead.")
{
    public string Command { get; } = command;

    public string ResolvedPath { get; } = resolvedPath;
}
