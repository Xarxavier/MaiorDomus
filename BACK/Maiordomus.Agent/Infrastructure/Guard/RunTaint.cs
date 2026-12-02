namespace Maiordomus.Agent.Infrastructure.Guard;

internal enum TaintState
{
    /// <summary>No mail content has entered this run.</summary>
    Clean,

    /// <summary>Mail content entered this run (or the resumed conversation): only read-only tools may run.</summary>
    Tainted,

    /// <summary>The state cannot be read. Callers treat it as tainted (fail closed).</summary>
    Unknown,
}

/// <summary>
/// The taint state of one headless Claude run: a private directory created by the agent for the run, holding a marker file
/// once any mail-derived content has entered the conversation. The <c>mcp-hooks</c> server writes the marker (durably,
/// before returning the content) and the <c>guard</c> PreToolUse hook reads it before every tool call, so both processes
/// agree without talking to each other. No network, a single file stat: fast enough to run before every tool call.
/// </summary>
internal sealed class RunTaint(string directory)
{
    /// <summary>Passed to the <c>mcp-hooks</c> server through the generated MCP config.</summary>
    public const string EnvironmentVariable = "MAIORDOMUS_RUN_STATE";

    /// <summary>The Claude session id of the run (resumed or assigned up front), for the persistent taint record.</summary>
    public const string SessionVariable = "MAIORDOMUS_RUN_SESSION";

    public const string MarkerName = "tainted";

    /// <summary>Written by the guard on every invocation: proof that Claude's PreToolUse hook really runs in this run.</summary>
    public const string HeartbeatName = "guard-ran";
    public const string DirectoryPrefix = "maiordomus-run-";

    public string Directory { get; } = directory;

    private string MarkerPath => Path.Combine(Directory, MarkerName);

    /// <summary>A fresh owner-only run directory under the temp folder; already tainted when <paramref name="tainted"/>.</summary>
    public static RunTaint Create(bool tainted)
    {
        var path = Path.Combine(Path.GetTempPath(), DirectoryPrefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            System.IO.Directory.CreateDirectory(path);
        }
        else
        {
            System.IO.Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var run = new RunTaint(path);
        if (tainted)
        {
            run.MarkTainted("the conversation already contained email content");
        }

        return run;
    }

    /// <summary>The run named by <see cref="EnvironmentVariable"/>, or null when this process is not part of a guarded run.</summary>
    public static RunTaint? FromEnvironment(Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } path ? new RunTaint(path) : null;

    /// <summary>
    /// Writes the marker and flushes it to disk before returning. Throws when it cannot: the caller must then not release
    /// mail content, because the guard would not know about it.
    /// </summary>
    public void MarkTainted(string reason)
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            throw new IOException("The run state directory is missing.");
        }

        using var stream = new FileStream(MarkerPath, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            Options = FileOptions.WriteThrough,
        });
        using var writer = new StreamWriter(stream);
        writer.Write(reason);
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    /// <summary>Records that the guard ran (best effort: a missing run directory is reported by the decision anyway).</summary>
    public void WriteHeartbeat()
    {
        if (System.IO.Directory.Exists(Directory))
        {
            File.WriteAllText(Path.Combine(Directory, HeartbeatName), "1");
        }
    }

    public bool GuardHasRun()
    {
        try
        {
            return File.Exists(Path.Combine(Directory, HeartbeatName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public TaintState Read()
    {
        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return TaintState.Unknown;
            }

            return File.Exists(MarkerPath) ? TaintState.Tainted : TaintState.Clean;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TaintState.Unknown;
        }
    }

    public void Delete()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a few bytes in the user's temp folder.
        }
    }
}

/// <summary>
/// What the <c>mcp-hooks</c> server does the moment mail content is about to enter a run: write the run's taint marker
/// (read by the guard before every later tool call) and record the run's Claude session as tainted in the persistent store
/// (read when a later message resumes it), both before the content is returned. Doing it here, not only after the run,
/// keeps the session tainted however the run ends: crash, timeout, oversized output or a killed agent.
/// </summary>
internal sealed class TaintRecorder(RunTaint run, TaintedSessions sessions, string? sessionId)
{
    public RunTaint Run { get; } = run;

    /// <summary>
    /// The recorder of a guarded run started by the agent, or null when this process was not started by one (the mail
    /// tools then refuse: outside a guarded run nothing would stop injected mail from using other tools).
    /// </summary>
    public static TaintRecorder? FromEnvironment(Func<string, string?> getEnvironmentVariable, TaintedSessions sessions) =>
        RunTaint.FromEnvironment(getEnvironmentVariable) is { } run
            ? new TaintRecorder(run, sessions, getEnvironmentVariable(RunTaint.SessionVariable) is { Length: > 0 } id ? id : null)
            : null;

    /// <summary>Throws (<see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>) when either record fails.</summary>
    public void Record(string reason)
    {
        Run.MarkTainted(reason);
        if (sessionId is not null)
        {
            sessions.Add(sessionId);
        }
    }

    public TaintState State() => Run.Read();
}
