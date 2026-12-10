using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>How the agent follows an update it asked a terminal for.</summary>
internal enum UpdateRestart
{
    /// <summary>The terminal said it restarts by itself (<c>restart: "auto"</c>).</summary>
    Auto,

    /// <summary>The terminal installed and waits for the user to confirm its restart on this machine.</summary>
    Confirm,

    /// <summary>No answer came (timeout, or the connection dropped first): it may be updating, or not.</summary>
    Unknown,
}

/// <summary>
/// The updates the agent asked terminals for, one per terminal instance (process id), so updates of several terminals never
/// replace each other. Each follows the instance that was asked: its connection dropping is the expected restart; the first
/// terminal of the same app that then says hello on the announced version (or, when none was announced, on another version
/// than before) is reported once as <c>updated</c>, and one back on its old version as <c>same_version</c>. When neither
/// version is known nothing is ever announced as updated. One gentle notice each is sent when a terminal that restarts by
/// itself keeps its connection for <see cref="RestartWindow"/> (<c>not_restarted</c>) and when a dropped one has not come
/// back within <see cref="ReturnWindow"/> (<c>not_returned</c>). Every watch is dropped silently after its time to live.
/// All of it lives in memory: an agent restart forgets it (the notices are best effort).
/// </summary>
internal sealed class TerminalUpdateWatches(string machine, TimeProvider time, Func<AgentFrame, Task> send, Action<string>? log = null)
{
    public static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ReturnWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AutoTimeToLive = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan ConfirmTimeToLive = TimeSpan.FromHours(24);

    private readonly Lock _gate = new();
    private readonly Dictionary<int, Watch> _watches = [];

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _watches.Count;
            }
        }
    }

    /// <summary>
    /// Starts following an update of <paramref name="client"/>, replacing only an earlier watch of that same instance. The version
    /// before is the one its hello reported, else <paramref name="from"/>; each version must already be checked.
    /// </summary>
    public void Follow(BridgeClient client, string? from, string? to, UpdateRestart restart)
    {
        lock (_gate)
        {
            if (_watches.Remove(client.Endpoint.Pid, out var previous))
            {
                previous.Dispose();
            }

            var watch = new Watch(client, client.Endpoint.App, client.Version ?? from, to);
            _watches[client.Endpoint.Pid] = watch;
            watch.Expiry = time.CreateTimer(_ => Expire(watch), null, restart == UpdateRestart.Auto ? AutoTimeToLive : ConfirmTimeToLive, Timeout.InfiniteTimeSpan);
            if (client.Completion.IsCompleted)
            {
                // It already went away to restart.
                MarkDropped(watch);
            }
            else if (restart == UpdateRestart.Auto)
            {
                watch.NoRestart = time.CreateTimer(_ => OnNoRestart(watch), null, RestartWindow, Timeout.InfiniteTimeSpan);
            }
        }
    }

    /// <summary><paramref name="client"/>'s connection is gone: when it was being updated, that is its restart, not an error.</summary>
    public bool Dropped(BridgeClient client)
    {
        lock (_gate)
        {
            if (!_watches.TryGetValue(client.Endpoint.Pid, out var watch) || !ReferenceEquals(watch.Client, client) || watch.Dropped)
            {
                return false;
            }

            MarkDropped(watch);
            return true;
        }
    }

    /// <summary>A terminal said hello: when it is one being updated, back on the new (or its old) version, the user is told once.</summary>
    public void Connected(BridgeClient client)
    {
        BridgeTerminalUpdateFrame? notice = null;
        lock (_gate)
        {
            if (client.Version is not { } version)
            {
                return;
            }

            foreach (var (pid, watch) in _watches)
            {
                if (pid == client.Endpoint.Pid || watch.App != client.Endpoint.App)
                {
                    continue;
                }

                var status = Outcome(watch, version);
                if (status is null)
                {
                    continue;
                }

                _watches.Remove(pid);
                watch.Dispose();
                notice = new BridgeTerminalUpdateFrame(machine, pid.ToString(System.Globalization.CultureInfo.InvariantCulture), status, version);
                break;
            }
        }

        if (notice is not null)
        {
            log?.Invoke(notice.Status == BridgeTerminalUpdateFrame.Updated
                ? $"The {client.Endpoint.App} terminal is back on version {notice.Version}."
                : $"The {client.Endpoint.App} terminal restarted but is still on version {notice.Version}.");
            _ = send(notice);
        }
    }

    /// <summary>Forgets every update (Work off).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            foreach (var watch in _watches.Values)
            {
                watch.Dispose();
            }

            _watches.Clear();
        }
    }

    /// <summary>
    /// <c>updated</c> on the announced version (or, with none announced, another version than before); <c>same_version</c> back on
    /// the old one after the drop; null otherwise, and always when neither version is known.
    /// </summary>
    private static string? Outcome(Watch watch, string version)
    {
        if (watch.To is { } to)
        {
            return version == to ? BridgeTerminalUpdateFrame.Updated
                : watch.Dropped && version == watch.Before ? BridgeTerminalUpdateFrame.SameVersion
                : null;
        }

        if (watch.Before is { } before)
        {
            return version != before ? BridgeTerminalUpdateFrame.Updated
                : watch.Dropped ? BridgeTerminalUpdateFrame.SameVersion
                : null;
        }

        return null;
    }

    /// <summary>The caller holds the lock.</summary>
    private void MarkDropped(Watch watch)
    {
        watch.Dropped = true;
        watch.NoRestart?.Dispose();
        watch.NoRestart = null;
        watch.NoReturn = time.CreateTimer(_ => OnNoReturn(watch), null, ReturnWindow, Timeout.InfiniteTimeSpan);
    }

    private void OnNoRestart(Watch watch) =>
        Notify(watch, w => !w.Dropped, BridgeTerminalUpdateFrame.NotRestarted, "The terminal did not restart after starting its update.");

    private void OnNoReturn(Watch watch) =>
        Notify(watch, _ => true, BridgeTerminalUpdateFrame.NotReturned, "The terminal has not come back after closing for its update.");

    /// <summary>Sends a gentle notice once, while the watch is still current; the watch stays, so a later return is still reported.</summary>
    private void Notify(Watch watch, Func<Watch, bool> still, string status, string line)
    {
        string instance;
        lock (_gate)
        {
            if (!_watches.TryGetValue(watch.Client.Endpoint.Pid, out var current) || !ReferenceEquals(current, watch) || !still(watch))
            {
                return;
            }

            instance = watch.Client.Endpoint.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        log?.Invoke(line);
        _ = send(new BridgeTerminalUpdateFrame(machine, instance, status, null));
    }

    private void Expire(Watch watch)
    {
        lock (_gate)
        {
            if (_watches.TryGetValue(watch.Client.Endpoint.Pid, out var current) && ReferenceEquals(current, watch))
            {
                _watches.Remove(watch.Client.Endpoint.Pid);
                watch.Dispose();
            }
        }
    }

    /// <summary>An update being followed: the instance asked, its app, its version before and the announced one (each null when unknown).</summary>
    private sealed class Watch(BridgeClient client, string app, string? before, string? to) : IDisposable
    {
        public BridgeClient Client { get; } = client;
        public string App { get; } = app;
        public string? Before { get; } = before;
        public string? To { get; } = to;
        public bool Dropped { get; set; }
        public ITimer? NoRestart { get; set; }
        public ITimer? NoReturn { get; set; }
        public ITimer? Expiry { get; set; }

        public void Dispose()
        {
            NoRestart?.Dispose();
            NoReturn?.Dispose();
            Expiry?.Dispose();
        }
    }
}
