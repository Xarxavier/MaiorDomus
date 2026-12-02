using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Config;

namespace Maiordomus.Agent.Infrastructure.Guard;

/// <summary>
/// Claude sessions that have had email content in their context, kept next to the agent config. Each chat message resumes
/// the conversation's session, so mail read once is still in the context of the next messages: a run resuming a tainted
/// session starts tainted, until the user starts a new conversation (<c>/new</c>, a new session).
/// Written by the <c>mcp-hooks</c> server (the moment mail content is released) and by the agent after every run, so
/// read-modify-writes take a cross-process lock file. Entries are never evicted. A store that cannot be read counts as
/// "every session tainted" (fail closed). The server keeps its own flag per conversation as well (sent back with the
/// prompt), so wiping this file does not untaint a session.
/// </summary>
internal sealed class TaintedSessions(string path)
{
    public const string FileName = "tainted-sessions.json";

    /// <summary>How long a writer waits for the lock before giving up (callers then fail closed).</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// What to do about an unreadable store. Names the file, not its full path (the message can reach the chat). Deleting it
    /// is safe: the server keeps its own taint flag per conversation, so it does not untaint a session.
    /// </summary>
    public const string UnreadableMessage =
        $"The agent's {FileName} (in its configuration folder, next to maiordomus-agent.json) cannot be read, so no session can be "
        + "recorded as having read email. Delete or repair that file, then try again; deleting it is safe, the server keeps "
        + "its own record.";

    public string Path { get; } = path;

    private string LockPath => Path + ".lock";

    public static TaintedSessions For(AgentConfigStore store) => new(System.IO.Path.Combine(store.Directory, FileName));

    public bool IsTainted(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        return Load() is not { } sessions || sessions.Contains(sessionId);
    }

    /// <summary>
    /// Records <paramref name="sessionId"/>. Throws <see cref="IOException"/> when it cannot (lock not obtained, disk error,
    /// or an unreadable store, which is left untouched: rewriting it would forget the sessions it held). Callers that
    /// release mail content treat the exception as "do not release" (fail closed).
    /// </summary>
    public void Add(string sessionId)
    {
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        using var _ = AcquireLock();
        var sessions = Load() ?? throw new IOException(UnreadableMessage);
        if (sessions.Contains(sessionId))
        {
            return;
        }

        sessions.Add(sessionId);
        var temp = Path + "." + Environment.ProcessId + ".tmp";
        File.Delete(temp);
        PrivateFile.Write(temp, JsonSerializer.Serialize(sessions));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Atomic replace; a reader holding the file open makes it fail briefly.
                File.Move(temp, Path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(25);
            }
        }
    }

    private FileStream AcquireLock()
    {
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            try
            {
                // The lock file stays on disk: a delete-pending file would make other processes fail instead of wait.
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>The sessions, an empty list when the file does not exist, or null when it is unreadable.</summary>
    private List<string>? Load()
    {
        try
        {
            // A document that is JSON "null" (or contains null entries) is as unreadable as broken JSON.
            return !File.Exists(Path) ? []
                : JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path)) is { } list && !list.Contains(null!) ? list
                : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
