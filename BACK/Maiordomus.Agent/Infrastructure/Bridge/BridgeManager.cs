using System.Globalization;
using System.Text.Json.Nodes;
using Maiordomus.Agent.Application;
using Maiordomus.Agent.Protocol;
using Maiordomus.Shared;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>
/// Keeps the agent connected to every terminal bridge on this machine and relays between them and the
/// server: the merged tab list and the terminals' events go up as <c>bridge_*</c> frames, commands from
/// the server go to the terminal that owns the tab. It lives as long as <c>run</c>, independent of the
/// server connection, which comes and goes (<see cref="AttachAsync"/> / <see cref="Detach"/>).
/// Terminals are found by scanning the bridges directory on every change it sees and every few seconds,
/// so a terminal that starts, restarts on a new port or exits is picked up without restarting the agent.
/// The user's Work switch starts and stops all of it (<see cref="StartAsync"/> / <see cref="StopAsync"/>):
/// stopped, no terminal connection, directory watch or rescan is left, and commands get <c>bridge_unavailable</c>.
/// Updates asked from chat (<c>install_update</c>) are followed per terminal instance by <see cref="TerminalUpdateWatches"/>
/// (timed with <paramref name="time"/>): the dropped connection is the expected restart, and the server hears how it ended.
/// </summary>
internal sealed class BridgeManager(
    string directory,
    string machine,
    Func<int, bool> isAlive,
    Action<string>? log = null,
    TimeSpan? requestTimeout = null,
    TimeSpan? rescanInterval = null,
    Func<string, string?>? projectOf = null,
    TimeProvider? time = null,
    TimeSpan? updateTimeout = null) : IBridgeCommands, IWorkSwitch, IAsyncDisposable
{
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultRescanInterval = TimeSpan.FromSeconds(5);

    /// <summary><c>install_update</c> makes the terminal check for a new version over the network first.</summary>
    public static readonly TimeSpan DefaultUpdateTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _updateTimeout = updateTimeout ?? DefaultUpdateTimeout;
    private TerminalUpdateWatches? _updates;

    /// <summary>The updates being followed, one per terminal instance.</summary>
    private TerminalUpdateWatches Updates =>
        LazyInitializer.EnsureInitialized(ref _updates, () => new TerminalUpdateWatches(machine, time ?? TimeProvider.System, SendQuietlyAsync, TryLog));

    private readonly Func<string, string?>? _projectOf = projectOf;

    /// <summary>Texts recently typed from chat, per tab, to tell them from prompts typed at the terminal.</summary>
    private readonly RecentSends _recent = new(time ?? TimeProvider.System);
    private readonly TimeSpan _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
    private readonly TimeSpan _rescanInterval = rescanInterval ?? DefaultRescanInterval;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, BridgeClient> _clients = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    private readonly SemaphoreSlim _changed = new(0);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private IAgentConnection? _server;
    private BridgeTabsFrame? _lastPublished;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _runStop;
    private Task? _loop;

    /// <summary>Set by <see cref="StopAsync"/> (Work off) until the next <see cref="StartAsync"/>: scans and commands do nothing.</summary>
    private volatile bool _stopped;

    /// <summary>How many updates started from chat are still being followed; exposed for tests and diagnostics.</summary>
    public int FollowedUpdates => Updates.Count;

    /// <summary>Whether the scan loop started by <see cref="StartAsync"/> runs.</summary>
    public bool Running
    {
        get
        {
            lock (_gate)
            {
                return _loop is not null;
            }
        }
    }

    /// <summary>Whether the bridges directory is being watched; exposed for tests and diagnostics.</summary>
    public bool Watching
    {
        get
        {
            lock (_gate)
            {
                return _watcher is not null;
            }
        }
    }

    public int ConnectedBridges
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    public IReadOnlyList<TerminalTab> Tabs
    {
        get
        {
            lock (_gate)
            {
                return MergedTabs();
            }
        }
    }

    /// <summary>Tabs of every terminal, in pid order; the caller holds the lock.</summary>
    private List<TerminalTab> MergedTabs() =>
        [.. _clients.Values.OrderBy(c => c.Endpoint.Pid)
            .SelectMany(c => c.Tabs.Select(t => c.SupportsDeliveryIds ? t with { DeliveryIds = true } : t))
            .DistinctBy(t => t.TabId).Take(BridgeRules.MaxTabs)];

    public Task SetEnabledAsync(bool enabled, CancellationToken ct) => enabled ? StartAsync() : StopAsync();

    /// <summary>Starts watching and scanning (once; a running manager is left as is).</summary>
    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            if (_loop is not null)
            {
                return;
            }

            _stopped = false;
            var stop = new CancellationTokenSource();
            lock (_gate)
            {
                _runStop = stop;
                _loop = Task.Run(() => RunAsync(stop.Token));
            }

            log?.Invoke("Terminal bridges on.");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    /// <summary>
    /// Stops everything bridge-related and waits for it: the scan loop with its directory watch and rescan wait,
    /// every terminal connection (their pending requests fail), queued change signals. <see cref="StartAsync"/>
    /// starts it all again; the server connection stays attached.
    /// </summary>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            _stopped = true;

            // Work off closes every terminal connection on purpose: updates being followed are forgotten.
            Updates.Clear();
            CancellationTokenSource? stop;
            Task? loop;
            lock (_gate)
            {
                (stop, loop) = (_runStop, _loop);
            }

            if (stop is not null && loop is not null)
            {
                try
                {
                    await stop.CancelAsync();
                    await loop;
                }
                catch (Exception ex)
                {
                    // The loop died on its own; it is stopped all the same.
                    TryLog($"The terminal bridge loop failed: {ex.GetType().Name}.");
                }
                finally
                {
                    // Always cleared, so a failed stop can never turn the next start into a no-op.
                    lock (_gate)
                    {
                        (_runStop, _loop) = (null, null);
                    }

                    stop.Dispose();
                }

                TryLog("Terminal bridges off.");
            }

            await DropClientsAsync();
            while (_changed.Wait(0))
            {
                // Signals from the old watch would only trigger a needless scan after the next start.
            }

            lock (_gate)
            {
                // The next start publishes its tabs even if they are the same as before.
                _lastPublished = null;
            }
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private void TryLog(string line)
    {
        try
        {
            log?.Invoke(line);
        }
        catch (Exception)
        {
            // Logging must never break stopping.
        }
    }

    /// <summary>Watches the bridges directory and rescans until cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var watcher = TryWatch();
        lock (_gate)
        {
            _watcher = watcher;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await ScanAsync(ct);
                    await _changed.WaitAsync(_rescanInterval, ct);
                    // Give a terminal that is writing its file a moment to finish.
                    await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"Scanning terminal bridges failed: {ex.Message}");
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_watcher, watcher))
                {
                    _watcher = null;
                }
            }

            watcher?.Dispose();
        }
    }

    /// <summary>One pass: connects new terminals, drops the ones whose file is gone or changed, publishes the result.</summary>
    public async Task ScanAsync(CancellationToken ct)
    {
        await _scanLock.WaitAsync(ct);
        try
        {
            if (_stopped)
            {
                return;
            }

            var endpoints = BridgeDiscovery.Scan(directory, isAlive, log).ToDictionary(e => e.FilePath, StringComparer.Ordinal);
            List<BridgeClient> stale;
            lock (_gate)
            {
                stale = [.. _clients.Values.Where(c => !endpoints.TryGetValue(c.Endpoint.FilePath, out var current) || current != c.Endpoint || c.Completion.IsCompleted)];
                foreach (var client in stale)
                {
                    _clients.Remove(client.Endpoint.FilePath);
                    Updates.Dropped(client);
                }
            }

            foreach (var client in stale)
            {
                await client.DisposeAsync();
            }

            foreach (var endpoint in endpoints.Values)
            {
                bool known;
                lock (_gate)
                {
                    known = _clients.ContainsKey(endpoint.FilePath);
                }

                if (!known)
                {
                    await ConnectAsync(endpoint, ct);
                }
            }
        }
        finally
        {
            _scanLock.Release();
        }

        await PublishAsync(ct);
    }

    public async Task AttachAsync(IAgentConnection server, CancellationToken ct)
    {
        lock (_gate)
        {
            _server = server;
            _lastPublished = null;
        }

        await PublishAsync(ct);
    }

    public void Detach(IAgentConnection server)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_server, server))
            {
                _server = null;
            }
        }
    }

    public async Task HandleAsync(BridgeCommandFrame command, IAgentConnection server, CancellationToken ct)
    {
        await server.SendAsync(await ExecuteAsync(command, ct), ct);
    }

    private async Task<BridgeResultFrame> ExecuteAsync(BridgeCommandFrame command, CancellationToken ct)
    {
        if (_stopped)
        {
            return new BridgeResultFrame(command.Id, false, "bridge_unavailable");
        }

        if (command.Kind == BridgeCommandKind.OpenTab)
        {
            return await OpenTabAsync(command, ct);
        }

        if (command.Kind == BridgeCommandKind.InstallUpdate)
        {
            return await InstallUpdateAsync(command, ct);
        }

        if (command.Kind == BridgeCommandKind.UpdateTarget)
        {
            return UpdateTarget(command);
        }

        // The server checks too, but the agent is the last stop before the user's terminal.
        var valid = BridgeRules.IsValidTabId(command.TabId) && command.Kind switch
        {
            BridgeCommandKind.SendText => BridgeRules.IsValidText(command.Text),
            BridgeCommandKind.Answer => BridgeRules.IsValidChoice(command.Choice),
            _ => true,
        };
        if (!valid)
        {
            return new BridgeResultFrame(command.Id, false, "invalid");
        }

        BridgeClient? owner;
        lock (_gate)
        {
            owner = _clients.Values.FirstOrDefault(c => c.Tabs.Any(t => t.TabId == command.TabId));
        }

        if (owner is null)
        {
            return new BridgeResultFrame(command.Id, false, "unknown_tab");
        }

        var request = new JsonObject { ["tabId"] = command.TabId };
        switch (command.Kind)
        {
            case BridgeCommandKind.SendText:
                request["type"] = "send_text";
                request["text"] = command.Text;
                if (owner.SupportsDeliveryIds && BridgeRules.IsValidDeliveryId(command.DeliveryId))
                {
                    request["deliveryId"] = command.DeliveryId;
                }

                // Before the request: even one that times out may have been typed.
                _recent.Remember(command.TabId, command.Text!);

                break;
            case BridgeCommandKind.Clear:
                request["type"] = "clear";
                break;
            case BridgeCommandKind.Answer:
                request["type"] = "answer";
                request["choice"] = command.Choice;
                break;
            case BridgeCommandKind.LastReply:
                request["type"] = "last_reply";
                break;
            default:
                request["type"] = "focus";
                break;
        }

        try
        {
            var response = await owner.RequestAsync(request, _requestTimeout, ct);
            if (response["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success) || !success)
            {
                return new BridgeResultFrame(command.Id, false, BridgeRules.ErrorCodeOf(BridgeClient.Str(response, "error")));
            }

            return command.Kind == BridgeCommandKind.LastReply
                ? new BridgeResultFrame(command.Id, true, null, Text: LastReplyText(response["result"] as JsonObject))
                : new BridgeResultFrame(command.Id, true, null);
        }
        catch (TimeoutException)
        {
            return new BridgeResultFrame(command.Id, false, "timeout");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return new BridgeResultFrame(command.Id, false, "bridge_unavailable");
        }
    }

    /// <summary>
    /// Opens a tab with Claude in an existing folder of this machine, on the terminal window the user is
    /// on: the one with the focused tab, else the most recently started (highest pid). The prompt follows
    /// the same rules as typed text, so it can never run a shell command.
    /// </summary>
    private async Task<BridgeResultFrame> OpenTabAsync(BridgeCommandFrame command, CancellationToken ct)
    {
        var cwd = command.Cwd;
        // Checked before Directory.Exists: a UNC or device path must never reach the file system.
        var valid = cwd is { Length: > 0 and <= BridgeRules.MaxPathLength } && LocalPaths.IsLocalAbsolute(cwd) && !BridgeRules.HasFormatCharacter(cwd)
            && BridgeRules.IsValidOpenTabTitle(command.Title) && (command.Text is null || BridgeRules.IsValidText(command.Text))
            && (command.Claude || command.Text is null);
        if (!valid)
        {
            return new BridgeResultFrame(command.Id, false, "invalid");
        }

        if (!Directory.Exists(cwd))
        {
            return new BridgeResultFrame(command.Id, false, "not_found");
        }

        BridgeClient? target;
        lock (_gate)
        {
            target = _clients.Values.FirstOrDefault(c => c.Tabs.Any(t => t.Focused))
                ?? _clients.Values.MaxBy(c => c.Endpoint.Pid);
        }

        if (target is null)
        {
            return new BridgeResultFrame(command.Id, false, "bridge_unavailable");
        }

        var request = new JsonObject { ["type"] = "open_tab", ["cwd"] = Path.GetFullPath(cwd!), ["claude"] = command.Claude };
        if (command.Title is not null)
        {
            request["title"] = command.Title;
        }

        if (command.Text is not null)
        {
            request["prompt"] = command.Text;
        }

        try
        {
            var response = await target.RequestAsync(request, _requestTimeout, ct);
            if (response["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success) || !success)
            {
                return new BridgeResultFrame(command.Id, false, BridgeRules.ErrorCodeOf(BridgeClient.Str(response, "error")));
            }

            var tabId = response["result"] is JsonObject result ? BridgeClient.Str(result, "tabId") : null;
            if (!BridgeRules.IsValidTabId(tabId))
            {
                tabId = null;
            }
            else if (command.Text is not null)
            {
                _recent.Remember(tabId!, command.Text);
            }

            return new BridgeResultFrame(command.Id, true, null, TabId: tabId);
        }
        catch (TimeoutException)
        {
            return new BridgeResultFrame(command.Id, false, "timeout");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return new BridgeResultFrame(command.Id, false, "bridge_unavailable");
        }
    }

    /// <summary>The terminal window an update goes to, as for <see cref="OpenTabAsync"/>: the one with the focused tab, else the most recent.</summary>
    private BridgeClient? UpdateTargetClient()
    {
        lock (_gate)
        {
            return _clients.Values.FirstOrDefault(c => c.Tabs.Any(t => t.Focused)) ?? _clients.Values.MaxBy(c => c.Endpoint.Pid);
        }
    }

    /// <summary>
    /// Says which terminal an update would go to, so the user confirms that exact one: its instance (process id), app, version and
    /// whether it is the focused window. Changes nothing. <c>update_unsupported</c> when it cannot update itself remotely.
    /// </summary>
    private BridgeResultFrame UpdateTarget(BridgeCommandFrame command)
    {
        var target = UpdateTargetClient();
        if (target is null)
        {
            return new BridgeResultFrame(command.Id, false, "bridge_unavailable");
        }

        if (!target.SupportsInstallUpdate)
        {
            return new BridgeResultFrame(command.Id, false, "update_unsupported");
        }

        bool focused;
        lock (_gate)
        {
            focused = target.Tabs.Any(t => t.Focused);
        }

        return new BridgeResultFrame(command.Id, true, null, Target: new TerminalUpdateTarget(
            target.Endpoint.Pid.ToString(CultureInfo.InvariantCulture), BridgeRules.Clean(target.Endpoint.App, BridgeRules.MaxAppLength), target.Version, focused));
    }

    /// <summary>
    /// Asks the terminal instance the user confirmed (<see cref="BridgeCommandFrame.Instance"/>) to install its latest version:
    /// <c>target_changed</c> when that instance is gone (the user is asked again rather than another window being updated),
    /// <c>update_unsupported</c> without a request when it cannot update itself remotely. Whatever the terminal answers is checked:
    /// an unknown status is <c>internal</c>, a malformed version is dropped. An install that started, or an answer that never came
    /// (it may be updating), is followed until the terminal comes back.
    /// </summary>
    private async Task<BridgeResultFrame> InstallUpdateAsync(BridgeCommandFrame command, CancellationToken ct)
    {
        if (!BridgeRules.IsValidInstance(command.Instance))
        {
            return new BridgeResultFrame(command.Id, false, "invalid");
        }

        var pid = int.Parse(command.Instance!, CultureInfo.InvariantCulture);
        BridgeClient? target;
        lock (_gate)
        {
            target = _clients.Values.FirstOrDefault(c => c.Endpoint.Pid == pid && !c.Completion.IsCompleted);
        }

        if (target is null)
        {
            return new BridgeResultFrame(command.Id, false, "target_changed");
        }

        if (!target.SupportsInstallUpdate)
        {
            return new BridgeResultFrame(command.Id, false, "update_unsupported");
        }

        JsonObject response;
        try
        {
            response = await target.RequestAsync(new JsonObject { ["type"] = "install_update" }, _updateTimeout, ct);
        }
        catch (TimeoutException)
        {
            Updates.Follow(target, null, null, UpdateRestart.Unknown);
            return new BridgeResultFrame(command.Id, false, "timeout");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The connection dropped before the answer: it may be restarting into the new version.
            Updates.Follow(target, null, null, UpdateRestart.Unknown);
            return new BridgeResultFrame(command.Id, false, "bridge_unavailable");
        }

        if (response["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success) || !success)
        {
            return new BridgeResultFrame(command.Id, false, BridgeRules.ErrorCodeOf(BridgeClient.Str(response, "error")));
        }

        var result = response["result"] as JsonObject;
        var status = result is null ? null : BridgeClient.Str(result, "status");
        if (status is not ("installing" or "up_to_date" or "in_progress"))
        {
            return new BridgeResultFrame(command.Id, false, "internal");
        }

        // Only an explicit "auto" means the terminal restarts by itself; anything else must not raise a false alarm.
        var restart = status == "installing" ? (BridgeClient.Str(result!, "restart") == "auto" ? "auto" : "confirm") : null;
        var update = new TerminalUpdateResult(
            status,
            BridgeRules.VersionOrNull(BridgeClient.Str(result!, "from")),
            BridgeRules.VersionOrNull(BridgeClient.Str(result!, "to")),
            BridgeRules.VersionOrNull(BridgeClient.Str(result!, "version")),
            restart);
        if (restart is not null)
        {
            Updates.Follow(target, update.From, update.To, restart == "auto" ? UpdateRestart.Auto : UpdateRestart.Confirm);
            TryLog($"The {target.Endpoint.App} terminal (pid {target.Endpoint.Pid}) is installing an update.");
        }

        return new BridgeResultFrame(command.Id, true, null, Update: update);
    }

    private async Task ConnectAsync(BridgeEndpoint endpoint, CancellationToken ct)
    {
        BridgeClient client;
        try
        {
            client = await BridgeClient.ConnectAsync(endpoint, OnEventAsync, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Never log the endpoint itself: it holds the token.
            log?.Invoke($"Could not connect to the {endpoint.App} terminal bridge (pid {endpoint.Pid}): {ex.GetType().Name}.");
            return;
        }

        lock (_gate)
        {
            _clients[endpoint.FilePath] = client;
        }

        log?.Invoke($"Connected to the {endpoint.App} terminal bridge (pid {endpoint.Pid}, {client.Tabs.Count} tab(s)).");
        _ = client.Completion.ContinueWith(_ => OnClosedAsync(client), TaskScheduler.Default).Unwrap();
        TrackBusy(client.Tabs);
        Updates.Connected(client);
    }

    private async Task OnClosedAsync(BridgeClient client)
    {
        bool removed;
        var updating = false;
        lock (_gate)
        {
            removed = _clients.TryGetValue(client.Endpoint.FilePath, out var current) && ReferenceEquals(current, client) && _clients.Remove(client.Endpoint.FilePath);
            if (removed)
            {
                // Marked together with the removal, so whoever sees the client gone also sees the update's restart under way.
                updating = Updates.Dropped(client);
            }
        }

        if (!removed)
        {
            return;
        }

        log?.Invoke(updating
            ? $"The {client.Endpoint.App} terminal bridge (pid {client.Endpoint.Pid}) disconnected to restart on its update."
            : $"The {client.Endpoint.App} terminal bridge (pid {client.Endpoint.Pid}) disconnected.");
        await client.DisposeAsync();
        // The next scan reconnects if the terminal is still there.
        _changed.Release();
        await PublishQuietlyAsync();
    }

    private async Task OnEventAsync(BridgeClient client, JsonObject message)
    {
        var type = BridgeClient.Str(message, "type");
        if (type == "tabs")
        {
            if (message["tabs"] is JsonArray tabs)
            {
                client.Tabs = BridgeClient.ParseTabs(tabs);
                TrackBusy(client.Tabs);
                await PublishQuietlyAsync();
            }

            return;
        }

        if (BridgeClient.Str(message, "tabId") is not { } tabId || !BridgeRules.IsValidTabId(tabId))
        {
            return;
        }

        var title = BridgeRules.Clean(BridgeClient.Str(message, "title"), BridgeRules.MaxTitleLength);
        AgentFrame? frame = type switch
        {
            "turn_finished" => new BridgeTurnFinishedFrame(
                machine,
                tabId,
                title,
                message["durationMs"] is JsonValue ms && ms.TryGetValue<long>(out var duration) && duration >= 0 ? duration : 0,
                BridgeRules.Clean(BridgeClient.Str(message, "text"), BridgeRules.MaxTextLength, singleLine: false),
                client.SupportsTurnPrompt ? ReadTurnPrompt(tabId, message) : null),
            "needs_you" => new BridgeNeedsYouFrame(
                machine,
                tabId,
                title,
                BridgeRules.Clean(BridgeClient.Str(message, "reason"), BridgeRules.MaxReasonLength),
                ReadOptions(message["options"] as JsonArray)),
            "send_dropped" => new BridgeSendDroppedFrame(
                machine,
                tabId,
                title,
                BridgeClient.Str(message, "deliveryId") is { } deliveryId && BridgeRules.IsValidDeliveryId(deliveryId) ? deliveryId : null),
            _ => null,
        };
        if (type == "turn_finished")
        {
            // After its prompt was matched: the texts still kept for the tab now age from here.
            _recent.SetBusy(tabId, busy: false);
        }

        if (frame is not null)
        {
            await SendQuietlyAsync(frame);
        }
    }

    /// <summary>Tells <see cref="RecentSends"/> which tabs are busy, so a text sent from chat is kept for the whole turn it starts.</summary>
    private void TrackBusy(IReadOnlyList<TerminalTab> tabs)
    {
        foreach (var tab in tabs)
        {
            _recent.SetBusy(tab.TabId, tab.State is "working" or "waiting");
        }
    }

    /// <summary>
    /// The user message that started a finished turn, or null: missing, not a string, over <see cref="BridgeRules.MaxPromptLength"/>
    /// (dropped, never trusted to be cut), blank once cleaned, or with a <c>promptSource</c> other than <c>terminal</c> or
    /// <c>bridge</c>. A <c>terminal</c> prompt that matches a text this agent typed into the tab from chat (<see cref="RecentSends"/>)
    /// is relabelled <c>bridge</c>; a match is consumed either way, so the same text typed later at the terminal is shown. The
    /// delivery id goes only with <c>bridge</c>. Secret-shaped parts are masked (<see cref="SecretMasker"/>). Never logged.
    /// </summary>
    private TurnPrompt? ReadTurnPrompt(string tabId, JsonObject message)
    {
        var source = BridgeClient.Str(message, "promptSource");
        if (source is not ("terminal" or "bridge") || BridgeRules.CleanPrompt(BridgeClient.Str(message, "prompt")) is not { } prompt)
        {
            return null;
        }

        var truncated = message["promptTruncated"] is JsonValue flag && flag.TryGetValue<bool>(out var cut) && cut;
        if (_recent.TryConsume(tabId, prompt, truncated))
        {
            source = "bridge";
        }

        var deliveryId = BridgeClient.Str(message, "deliveryId");

        // Matched above on the text as typed; what leaves the machine has its secret-shaped parts hidden (the server masks again).
        return new TurnPrompt(
            SecretMasker.MaskSecrets(prompt, truncated).Text, truncated, source, source == "bridge" && BridgeRules.IsValidDeliveryId(deliveryId) ? deliveryId : null);
    }

    /// <summary>The <c>last_reply</c> text, cleaned like <c>turn_finished</c> but keeping its end when too long; null when empty.</summary>
    private static string? LastReplyText(JsonObject? result)
    {
        var text = BridgeRules.Clean(result is null ? null : BridgeClient.Str(result, "text"), int.MaxValue, singleLine: false);
        if (text.Length > BridgeRules.MaxTextLength)
        {
            var start = text.Length - BridgeRules.MaxTextLength;
            text = text[(char.IsLowSurrogate(text[start]) ? start + 1 : start)..];
        }

        return text.Length == 0 ? null : text;
    }

    private static List<BridgeOptionItem> ReadOptions(JsonArray? items)
    {
        var options = new List<BridgeOptionItem>();
        foreach (var item in items ?? [])
        {
            if (options.Count == BridgeRules.MaxOptions)
            {
                break;
            }

            if (item is JsonObject option && BridgeClient.Str(option, "choice") is { } choice && BridgeRules.IsValidChoice(choice) && options.All(o => o.Choice != choice))
            {
                var label = BridgeRules.Clean(BridgeClient.Str(option, "label"), BridgeRules.MaxLabelLength);
                options.Add(new BridgeOptionItem(choice, label.Length == 0 ? choice : label));
            }
        }

        return options;
    }

    /// <summary>
    /// Sends the tab list when it changed since the last one this server connection got. With no terminal
    /// ever reported on this connection nothing is sent, so a machine without a terminal never offers Work mode.
    /// </summary>
    private async Task PublishAsync(CancellationToken ct)
    {
        await _publishLock.WaitAsync(ct);
        try
        {
            IAgentConnection? server;
            int bridges;
            List<TerminalTab> tabs;
            lock (_gate)
            {
                server = _server;
                if (server is null)
                {
                    return;
                }

                bridges = _clients.Count;
                tabs = MergedTabs();
            }

            // Outside the lock: finding a tab's project may read its repository's git config.
            var frame = new BridgeTabsFrame(machine, bridges, WithProjects(tabs));
            lock (_gate)
            {
                if (!ReferenceEquals(server, _server) || (_lastPublished is null && frame.Bridges == 0)
                    || (_lastPublished is { } last && Same(last, frame)))
                {
                    // A new server connection publishes its own list when it attaches.
                    return;
                }

                _lastPublished = frame;
            }

            await server.SendAsync(frame, ct);
        }
        finally
        {
            _publishLock.Release();
        }
    }

    private async Task PublishQuietlyAsync()
    {
        try
        {
            await PublishAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The server connection is gone; the next attach publishes again.
            log?.Invoke($"Could not send the terminal tabs to the server: {ex.Message}");
        }
    }

    private async Task SendQuietlyAsync(AgentFrame frame)
    {
        IAgentConnection? server;
        lock (_gate)
        {
            server = _server;
        }

        if (server is null)
        {
            return;
        }

        try
        {
            await server.SendAsync(frame, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log?.Invoke($"Could not send a terminal event to the server: {ex.Message}");
        }
    }

    /// <summary>Each tab with the project (normalized git remote) of its working directory, when it has one.</summary>
    private List<TerminalTab> WithProjects(List<TerminalTab> tabs)
    {
        if (_projectOf is null)
        {
            return tabs;
        }

        return [.. tabs.Select(tab => tab.Cwd is { } cwd && ProjectOf(cwd) is { } project ? tab with { Project = project } : tab)];
    }

    private string? ProjectOf(string cwd)
    {
        try
        {
            return _projectOf!(cwd);
        }
        catch (Exception ex)
        {
            TryLog($"Could not read the project of a terminal tab: {ex.Message}");
            return null;
        }
    }

    private static bool Same(BridgeTabsFrame a, BridgeTabsFrame b) =>
        a.Bridges == b.Bridges && a.Tabs.SequenceEqual(b.Tabs);

    private FileSystemWatcher? TryWatch()
    {
        try
        {
            Directory.CreateDirectory(directory);
            var watcher = new FileSystemWatcher(directory, "*.json") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            FileSystemEventHandler signal = (_, _) => _changed.Release();
            watcher.Created += signal;
            watcher.Changed += signal;
            watcher.Deleted += signal;
            watcher.Renamed += (_, _) => _changed.Release();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            // Without notifications the periodic rescan still finds terminals, only a few seconds later.
            log?.Invoke($"Watching {directory} failed ({ex.GetType().Name}); rescanning every {_rescanInterval.TotalSeconds:0} s.");
            return null;
        }
    }

    private async Task DropClientsAsync()
    {
        List<BridgeClient> clients;
        lock (_gate)
        {
            clients = [.. _clients.Values];
            _clients.Clear();
        }

        foreach (var client in clients)
        {
            await client.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        lock (_gate)
        {
            _server = null;
        }
    }
}
