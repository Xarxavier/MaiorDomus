using System.Diagnostics;

namespace Maiordomus.Agent.Infrastructure.Updates;

/// <summary>A program to start, with its arguments passed one by one (never through a shell string).</summary>
internal sealed record InstallerCommand(string FileName, IReadOnlyList<string> Arguments);

/// <summary>Starts the installer in a window of its own, detached from this process, so it can stop and replace this executable.</summary>
internal interface IInstallerLauncher
{
    /// <summary>True when the process was started.</summary>
    bool Launch(InstallerCommand command);
}

internal static class WindowsInstaller
{
    /// <summary>Characters a URL may keep in <see cref="Uri.AbsoluteUri"/> that are inert inside a PowerShell single-quoted string.</summary>
    private const string SafeUrlCharacters = "-._~:/?#[]@!$&()*+,;=%";

    /// <summary>
    /// <c>powershell -NoProfile -NoExit -ExecutionPolicy Bypass -Command "irm '&lt;install.ps1&gt;' | iex"</c>: the same
    /// one-line installer the panel shows, which updates in place and keeps the configuration. <c>-NoExit</c> keeps the
    /// window open so its summary can be read. Null when the URL holds anything that could leave the quoted literal.
    /// </summary>
    public static InstallerCommand? Command(Uri installScript)
    {
        var url = installScript.AbsoluteUri;
        if (installScript.Scheme is not ("https" or "http")
            || !url.All(c => char.IsAsciiLetterOrDigit(c) || SafeUrlCharacters.Contains(c)))
        {
            return null;
        }

        return new InstallerCommand(
            "powershell.exe",
            ["-NoProfile", "-NoExit", "-ExecutionPolicy", "Bypass", "-Command", $"irm '{url}' | iex"]);
    }
}

/// <summary>
/// Shell execution gives the installer a new console window instead of this one, and the process is not waited for,
/// so this executable can exit and be replaced while the installer runs.
/// </summary>
internal sealed class ProcessInstallerLauncher : IInstallerLauncher
{
    public bool Launch(InstallerCommand command)
    {
        var startInfo = new ProcessStartInfo(command.FileName) { UseShellExecute = true };
        foreach (var argument in command.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
