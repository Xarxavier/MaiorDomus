using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>One running terminal's bridge, read from its discovery file.</summary>
internal sealed record BridgeEndpoint(string FilePath, int Pid, int Port, string Token, string App);

/// <summary>
/// Finds the terminals that expose the bridge on this machine: each writes <c>&lt;bridges dir&gt;/&lt;pid&gt;.json</c>
/// (docs/TERMINAL-BRIDGE.md, "Discovery"). A file is only trusted while its process runs; files of dead
/// processes are deleted, so a stale port can never be reused by another program to receive our token.
/// </summary>
internal static class BridgeDiscovery
{
    public const string DirectoryVariable = "MAIORDOMUS_BRIDGES_DIR";

    /// <summary>Discovery files are tiny; anything larger is not one.</summary>
    private const long MaxFileBytes = 64 * 1024;

    public static string ResolveDirectory() =>
        ResolveDirectory(Environment.GetEnvironmentVariable, OperatingSystem.IsWindows(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// <c>%LOCALAPPDATA%\maiordomus\bridges</c> on Windows, <c>${XDG_STATE_HOME:-~/.local/state}/maiordomus/bridges</c>
    /// elsewhere; <c>MAIORDOMUS_BRIDGES_DIR</c> overrides both.
    /// </summary>
    public static string ResolveDirectory(Func<string, string?> environment, bool isWindows, string home)
    {
        if (environment(DirectoryVariable) is { Length: > 0 } overridden)
        {
            return overridden;
        }

        if (isWindows)
        {
            var local = environment("LOCALAPPDATA") is { Length: > 0 } value ? value : Path.Combine(home, "AppData", "Local");
            return Path.Combine(local, "maiordomus", "bridges");
        }

        var state = environment("XDG_STATE_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(home, ".local", "state");
        return Path.Combine(state, "maiordomus", "bridges");
    }

    public static IReadOnlyList<BridgeEndpoint> Scan(string directory, Func<int, bool> isAlive, Action<string>? log = null)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var endpoints = new List<BridgeEndpoint>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (Read(path) is not { } endpoint)
            {
                continue;
            }

            if (!isAlive(endpoint.Pid))
            {
                TryDelete(path, log);
                continue;
            }

            endpoints.Add(endpoint);
        }

        return [.. endpoints.OrderBy(e => e.Pid)];
    }

    public static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Null for anything that is not a protocol-1 discovery file with a usable port and token.</summary>
    private static BridgeEndpoint? Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root)
            {
                return null;
            }

            return Int(root, "protocol") == 1
                && Int(root, "pid") is > 0 and var pid
                && Int(root, "port") is > 0 and <= 65535 and var port
                && Str(root, "token") is { Length: > 0 and <= 512 } token
                ? new BridgeEndpoint(path, pid, port, token, Str(root, "app") ?? "terminal")
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Being written right now, or not ours: the next scan looks again.
            return null;
        }
    }

    private static void TryDelete(string path, Action<string>? log)
    {
        try
        {
            File.Delete(path);
            log?.Invoke($"Removed the bridge file of a terminal that is no longer running: {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static int? Int(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static string? Str(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
