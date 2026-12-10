using System.Collections.Concurrent;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.CancelPendingPrompts;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.GetUndeliveredReplies;
using Maiordomus.Application.Features.Conversations.IsPromptInFlight;
using Maiordomus.Application.Features.Conversations.RecordAgentError;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.RecordReplyDelivery;
using Maiordomus.Application.Features.Conversations.ReleasePrompt;
using Maiordomus.Application.Features.Conversations.RequeueMissingSession;
using Maiordomus.Application.Features.Workspace.GetSelection;

namespace Maiordomus.Host.Agents;

/// <summary>
/// Tracks the live agent connections of each user and moves prompts, replies and terminal commands
/// between them, the queue and the chat. A user may run one agent per machine: connections of
/// different machines coexist, and a new connection for the same machine name replaces the old one.
/// One prompt is in flight per user, on the selected machine when it is online, else on any; the
/// queue itself lives in the database, so nothing is lost when the server or an agent restarts.
/// Every frame is attributed to the user of the token that opened the socket and to the machine of
/// that socket, never to ids in the frame. The user's switches are applied here too: with Work off the
/// agents are told to stop their terminals and terminal traffic is dropped, and while the assistant is
/// asleep no agent of the user stays connected.
/// </summary>
public sealed class AgentHub(
    IServiceScopeFactory scopes,
    IEnumerable<IChatChannel> channels,
    TimeProvider time,
    ILogger<AgentHub> logger,
    IHostApplicationLifetime? lifetime = null) : IAgentRelay
{
    public const string ReplacedReason = "Replaced by a newer agent connection";
    public const string RevokedReason = "Token revoked";
    public const string AsleepReason = "Assistant asleep";
    public const string TimedOutText = "Your agent did not answer within 10 minutes, so I stopped waiting. Please send your message again.";
    public const string FallbackErrorCode = "msnAgentClaudeFailed";
    public const int MaxErrorCodeLength = 64;
    public const int MaxLoggedErrorLength = 200;
    public const string AgentErrorText = "Your agent could not answer this message. Please try again.";

    /// <summary>
    /// Sent once per prompt when the agent carrying it disconnected, no agent of the user came back within
    /// <see cref="DisconnectNoticeGrace"/>, and the prompt still waits; it is sent again when one connects.
    /// </summary>
    public const string DisconnectedText = "Your agent disconnected; I'll continue when it reconnects.";

    /// <summary>
    /// How long after the agent carrying a prompt dropped the user is told: a restart or a network blip reconnects within
    /// it, and then nothing is said (and the chat's indicator keeps going).
    /// </summary>
    public static readonly TimeSpan DisconnectNoticeGrace = TimeSpan.FromSeconds(20);

    /// <summary>Sent once, best-effort, when a reply is given up after <see cref="GetUndeliveredRepliesHandler.MaxAge"/>.</summary>
    public const string GivenUpText = "I couldn't deliver one of my replies for 2 hours, so I dropped it. Ask again if you still need it.";

    /// <summary>While replies wait undelivered, their number and the oldest age are logged this often.</summary>
    public static readonly TimeSpan UndeliveredGaugeInterval = TimeSpan.FromMinutes(10);

    /// <summary>How long recording a delivery outcome (or reading undelivered replies) may take.</summary>
    public static readonly TimeSpan RecordTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The longest a disconnect notice waits, under the queue lock, for the chat's indicator to stop.</summary>
    public static readonly TimeSpan StopWorkingBound = TimeSpan.FromSeconds(3);

    /// <summary>The agent's error for a prompt the user stopped; it gets <see cref="CancelledText"/> and no sad reaction.</summary>
    public const string CancelledErrorCode = "msnAgentClaudeCancelled";
    public const string CancelledText = "⏹ Stopped. Send a new message whenever you like.";

    /// <summary>
    /// The agent's error for a resumed session Claude did not find on its machine (only sent for prompts marked
    /// <c>requeueOnMissingSession</c>): the prompt goes back to the queue and out again as a new session with context. The user
    /// is told nothing.
    /// </summary>
    public const string SessionNotFoundErrorCode = "msnAgentClaudeSessionNotFound";

    /// <summary>Reaction set on the user's message when its prompt failed or timed out (a standard Telegram reaction).</summary>
    public const string FailedReaction = "😢";

    /// <summary>Response header of a refused upgrade while the user's assistant is asleep; its value is <see cref="AsleepState"/>.</summary>
    public const string StateHeader = "X-Maiordomus-Agent-State";
    public const string AsleepState = "asleep";

    /// <summary>Upgrade header carrying the machine name, so replacement is decided before any frame arrives.</summary>
    public const string MachineHeader = "X-Maiordomus-Machine";

    /// <summary>A terminal command nobody waits for and the agent never answers is forgotten after this; the user just sees no failure.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, UserAgents> _users = new();

    /// <summary>Which user and connection each live socket belongs to; a socket missing here is ignored.</summary>
    private readonly ConcurrentDictionary<IAgentSocket, (Guid UserId, Connection Connection)> _sockets = new(ReferenceEqualityComparer.Instance);

    private readonly ConcurrentDictionary<string, PendingCommand> _commands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _pumpLocks = new();
    private readonly Dictionary<string, IChatChannel> _channels = channels.ToDictionary(c => c.Name);

    /// <summary>Notices and redeliveries running off the frame, connection and heartbeat paths.</summary>
    private readonly List<Task> _background = [];

    /// <summary>Users whose reply is being handed out right now (at once or again): one attempt per user at a time.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _redelivering = new();

    /// <summary>Undelivered replies whose failure was already logged as a Warning: later attempts log at Debug.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _warnedReplies = new();

    private DateTimeOffset _lastGaugeAt = DateTimeOffset.MinValue;

    private CancellationToken Stopping => lifetime?.ApplicationStopping ?? CancellationToken.None;

    /// <summary>Terminal commands still waiting for their result; exposed for tests and diagnostics.</summary>
    public int PendingCommandCount => _commands.Count;

    /// <summary>
    /// Whether the hub still treats <paramref name="socket"/> as a live connection; exposed for tests and
    /// diagnostics. A replaced or removed socket stops being current before it is closed.
    /// </summary>
    public bool IsCurrent(IAgentSocket socket) => _sockets.ContainsKey(socket);

    public AgentPresence GetPresence(Guid userId)
    {
        var machines = GetMachines(userId);
        if (machines.Count == 0)
        {
            return new AgentPresence(false, null, null);
        }

        var latest = machines.MaxBy(m => m.LastSeenAt)!;
        return new AgentPresence(machines.Any(m => m.Online), latest.LastSeenAt, machines.Where(m => m.AgentVersion is not null).MaxBy(m => m.LastSeenAt)?.AgentVersion);
    }

    public IReadOnlyList<MachinePresence> GetMachines(Guid userId)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return [];
        }

        lock (agents.Gate)
        {
            var live = agents.Live.Select(c => new MachinePresence(c.Machine, true, c.LastSeenAt, c.AgentVersion, c.Tabs is not null, c.Tabs ?? [], c.CanUpdateTerminal));
            var offline = agents.Known
                .Where(k => agents.Live.All(c => c.Machine != k.Key))
                .Select(k => new MachinePresence(k.Key, false, k.Value.LastSeenAt, k.Value.AgentVersion, false, []));
            return [.. live.Concat(offline).OrderBy(m => m.Name, StringComparer.Ordinal)];
        }
    }

    /// <summary>Connects an agent that sent no machine name: it counts as machine <see cref="BridgeRules.DefaultMachine"/>.</summary>
    public Task<bool> ConnectAsync(Guid userId, Guid tokenId, IAgentSocket socket, CancellationToken ct) =>
        ConnectAsync(userId, tokenId, machine: null, socket, ct);

    /// <summary>Reads the user's switches, then connects (see the overload taking <see cref="AgentSwitches"/>).</summary>
    public async Task<bool> ConnectAsync(Guid userId, Guid tokenId, string? machine, IAgentSocket socket, CancellationToken ct) =>
        await ConnectAsync(userId, tokenId, machine, socket, await ReadSwitchesAsync(userId, ct), ct);

    /// <summary>
    /// The user's switches from storage, stamped with the hub's switch counter taken before the read. The agent
    /// endpoint reads them before accepting the socket, so a storage failure never strands an accepted socket.
    /// </summary>
    public async Task<AgentSwitches> ReadSwitchesAsync(Guid userId, CancellationToken ct)
    {
        var agents = _users.GetOrAdd(userId, _ => new UserAgents());
        long stamp;
        lock (agents.Gate)
        {
            stamp = agents.SwitchStamp;
        }

        var selection = await SelectionAsync(userId, ct);
        return new AgentSwitches(selection.Asleep, selection.WorkOn, stamp);
    }

    /// <summary>Connects an agent that announced no capabilities on its upgrade (agents before 0.7.0).</summary>
    public Task<bool> ConnectAsync(Guid userId, Guid tokenId, string? machine, IAgentSocket socket, AgentSwitches switches, CancellationToken ct) =>
        ConnectAsync(userId, tokenId, machine, [], socket, switches, ct);

    /// <summary>
    /// Registers a new agent connection and tells it the user's Work switch. The switches read before take effect
    /// before the connection is live, unless a switch changed since that read (the hub's own values are then
    /// newer). Returns false when the user's assistant is asleep: the agent got <c>sleep</c>, its socket is
    /// closed and it never was live.
    /// </summary>
    /// <param name="capabilities">
    /// The known capabilities of the upgrade's <see cref="AgentProtocol.CapabilitiesHeader"/>, in effect until the agent's
    /// <c>hello</c> replaces them, so the prompt sent on connect already uses them.
    /// </param>
    public async Task<bool> ConnectAsync(Guid userId, Guid tokenId, string? machine, IReadOnlyList<string> capabilities, IAgentSocket socket, AgentSwitches switches, CancellationToken ct)
    {
        var agents = _users.GetOrAdd(userId, _ => new UserAgents());
        var connection = new Connection(socket, tokenId, BridgeRules.MachineNameOrDefault(machine), time.GetUtcNow()) { Capabilities = capabilities };
        List<Connection> replaced = [];
        bool asleep;
        bool workOn;
        lock (agents.Gate)
        {
            if (agents.SwitchStamp == switches.Stamp)
            {
                agents.Asleep = switches.Asleep;
                agents.WorkEnabled = switches.WorkEnabled;
            }

            (asleep, workOn) = (agents.Asleep, agents.WorkEnabled);
            if (!asleep)
            {
                replaced = TakeOver(agents, connection, connection.Machine);
                // Registered before it becomes visible as live, so a takeover racing this connect cannot
                // re-register a connection it already removed, and frames never miss a live connection.
                _sockets[socket] = (userId, connection);
                agents.Live.Add(connection);
                // An agent is back: a disconnect notice still waiting out its grace is not needed any more.
                CancelDisconnectNotice(agents);
            }
        }

        if (asleep)
        {
            logger.LogInformation("Agent of user {UserId} on machine {Machine} refused: the assistant is asleep.", userId, connection.Machine);
            await SendQuietlyAsync(userId, socket, AgentProtocol.Sleep(), ct);
            await CloseQuietlyAsync(socket, AgentCloseStatus.Normal, AsleepReason, ct);
            return false;
        }

        logger.LogInformation("Agent of user {UserId} on machine {Machine} connected.", userId, connection.Machine);
        await CloseReplacedAsync(replaced, ct);
        // Every connect carries the switch, so an agent that missed a change while disconnected obeys it.
        await SendQuietlyAsync(userId, socket, AgentProtocol.WorkState(workOn), ct);
        // Only a trigger: the pump decides, under its lock, whether the in-flight prompt lost its connection.
        await PumpAsync(userId, ct);
        await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
        return true;
    }

    public async Task DisconnectAsync(Guid userId, IAgentSocket socket)
    {
        // Only a current socket counts: a replaced or revoked one closing late must change nothing.
        if (!_sockets.TryGetValue(socket, out var entry) || entry.UserId != userId || !_sockets.TryRemove(socket, out _))
        {
            return;
        }

        var removal = Remove(userId, entry.Connection);
        logger.LogInformation("Agent of user {UserId} on machine {Machine} disconnected.", userId, entry.Connection.Machine);
        await AfterRemovalAsync(userId, removal, notify: true, CancellationToken.None);
    }

    public async Task HandleFrameAsync(Guid userId, IAgentSocket socket, string json, CancellationToken ct)
    {
        if (!_sockets.TryGetValue(socket, out var entry) || entry.UserId != userId)
        {
            return;
        }

        var connection = entry.Connection;
        var frame = AgentProtocol.Parse(json);
        if (frame is null)
        {
            logger.LogWarning("Ignored an unknown or malformed frame from the agent of user {UserId}.", userId);
            return;
        }

        Touch(userId, connection, (frame as AgentHelloFrame)?.AgentVersion);
        if (frame is AgentHelloFrame hello)
        {
            await ApplyCapabilitiesAsync(userId, connection, hello.Capabilities, ct);
        }

        switch (frame)
        {
            case AgentHelloFrame { Machine: { } machine } when machine != connection.Machine:
                await RenameAsync(userId, connection, machine, ct);
                break;
            case AgentReplyFrame reply:
                await HandleReplyAsync(userId, connection.Machine, reply, ct);
                await PumpAsync(userId, ct);
                break;
            case AgentErrorFrame error:
                await HandleErrorAsync(userId, connection, error, ct);
                await PumpAsync(userId, ct);
                break;
            case AgentProgressFrame progress:
                await HandleProgressAsync(userId, connection, progress, ct);
                break;
            case AgentBridgeTabsFrame or AgentBridgeTurnFinishedFrame or AgentBridgeNeedsYouFrame or AgentBridgeSendDroppedFrame or AgentBridgeTerminalUpdateFrame
                when !IsWorkOn(userId):
                // Work is off: whatever a terminal still reports (sent before the agent stopped it) is dropped. A confirmed
                // update whose final news is dropped here is forgotten when its notice window expires.
                break;
            case AgentBridgeTabsFrame tabs:
                connection.Tabs = tabs.Available ? tabs.Tabs : null;
                await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
                break;
            case AgentBridgeTurnFinishedFrame turn:
                await RaiseAsync(e => e.TurnFinishedAsync(userId, new BridgeTurnFinished(connection.Machine, turn.TabId, turn.Title, turn.DurationMs, turn.Text, turn.Prompt), ct));
                break;
            case AgentBridgeNeedsYouFrame needs:
                await RaiseAsync(e => e.NeedsYouAsync(userId, new BridgeNeedsYou(connection.Machine, needs.TabId, needs.Title, needs.Reason, needs.Options), ct));
                break;
            case AgentBridgeSendDroppedFrame dropped:
                await RaiseAsync(e => e.SendDroppedAsync(userId, new BridgeSendDropped(connection.Machine, dropped.TabId, dropped.Title, dropped.DeliveryId), ct));
                break;
            case AgentBridgeResultFrame result:
                await HandleBridgeResultAsync(userId, connection, result, ct);
                break;
            case AgentBridgeTerminalUpdateFrame update:
                await NotifyTerminalUpdateAsync(userId, new BridgeTerminalUpdated(connection.Machine, update.Instance, update.Status, update.Version), ct);
                break;
        }
    }

    public InFlightRun? GetInFlightRun(Guid userId)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return null;
        }

        lock (agents.Gate)
        {
            return agents is { InFlight: { } prompt, InFlightMachine: { } machine }
                ? new InFlightRun(prompt.Id, machine, prompt.SessionId is not null && prompt.SessionTainted)
                : null;
        }
    }

    public async Task<bool> PromptQueuedAsync(Guid userId, CancellationToken ct)
    {
        if (LiveConnections(userId).Count == 0)
        {
            return false;
        }

        await PumpAsync(userId, ct);
        return true;
    }

    public async Task ResetAsync(Guid userId, Guid conversationId, CancellationToken ct)
    {
        // Every machine may serve the next prompt, so every agent forgets the old session.
        foreach (var connection in LiveConnections(userId))
        {
            await SendQuietlyAsync(userId, connection.Socket, AgentProtocol.Reset(conversationId), ct);
        }
    }

    public async Task<BridgeCommandOutcome> SendBridgeCommandAsync(Guid userId, string machine, BridgeCommand command, CancellationToken ct)
    {
        if (!BridgeRules.IsValid(command))
        {
            return BridgeCommandOutcome.Invalid;
        }

        if (!IsWorkOn(userId))
        {
            return BridgeCommandOutcome.WorkDisabled;
        }

        var connection = LiveConnections(userId).FirstOrDefault(c => c.Machine == machine);
        if (connection is null)
        {
            return BridgeCommandOutcome.MachineOffline;
        }

        if (command.NeedsTerminal && connection.Tabs is null)
        {
            return BridgeCommandOutcome.NoBridge;
        }

        var id = Guid.CreateVersion7(time.GetUtcNow()).ToString();
        var now = time.GetUtcNow();
        _commands[id] = new PendingCommand(userId, connection, command.Kind, command.TabId, now + CommandTimeout, Waiter: null);
        await SendQuietlyAsync(userId, connection.Socket, AgentProtocol.Bridge(id, command), ct);
        return BridgeCommandOutcome.Sent;
    }

    public async Task<BridgeCommandResult> RequestAsync(Guid userId, string machine, BridgeCommand command, TimeSpan timeout, CancellationToken ct)
    {
        if (!BridgeRules.IsValid(command))
        {
            return BridgeCommandResult.NotSent(BridgeCommandOutcome.Invalid);
        }

        if (!IsWorkOn(userId))
        {
            return BridgeCommandResult.NotSent(BridgeCommandOutcome.WorkDisabled);
        }

        var connection = LiveConnections(userId).FirstOrDefault(c => c.Machine == machine);
        if (connection is null)
        {
            return BridgeCommandResult.NotSent(BridgeCommandOutcome.MachineOffline);
        }

        if (command.NeedsTerminal && connection.Tabs is null)
        {
            return BridgeCommandResult.NotSent(BridgeCommandOutcome.NoBridge);
        }

        var id = Guid.CreateVersion7(time.GetUtcNow()).ToString();
        var waiter = new TaskCompletionSource<BridgeCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands[id] = new PendingCommand(userId, connection, command.Kind, command.TabId, time.GetUtcNow() + timeout, waiter);
        try
        {
            // A connection that left between the lookup and this point never answers: the wait times out.
            await SendQuietlyAsync(userId, connection.Socket, AgentProtocol.Bridge(id, command), ct);
            return await waiter.Task.WaitAsync(timeout, time, ct);
        }
        catch (TimeoutException)
        {
            return BridgeCommandResult.Failed("timeout");
        }
        finally
        {
            _commands.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// The socket stops being current before it is closed, so frames it still sends are ignored and no
    /// prompt goes out on it. An in-flight prompt is treated as on any disconnect: it is sent again on
    /// another live connection of the user, or when the agent reconnects with a valid token (or times out).
    /// </summary>
    public async Task DisconnectTokenAsync(Guid tokenId, CancellationToken ct)
    {
        foreach (var (socket, entry) in _sockets.ToArray())
        {
            if (entry.Connection.TokenId != tokenId || !_sockets.TryRemove(socket, out _))
            {
                continue;
            }

            var removal = Remove(entry.UserId, entry.Connection);
            logger.LogInformation("Agent of user {UserId} disconnected: its token was revoked.", entry.UserId);
            await CloseQuietlyAsync(socket, AgentCloseStatus.Normal, RevokedReason, ct);
            // A revoked token is the user's own doing: no "I'll continue when it reconnects".
            await AfterRemovalAsync(entry.UserId, removal, notify: false, ct);
        }
    }

    public async Task SetWorkEnabledAsync(Guid userId, bool enabled, CancellationToken ct)
    {
        var agents = _users.GetOrAdd(userId, _ => new UserAgents());
        List<Connection> live;
        lock (agents.Gate)
        {
            agents.WorkEnabled = enabled;
            agents.SwitchStamp++;
            live = [.. agents.Live];
            if (!enabled)
            {
                // The agents drop their terminals; until they report them again there is nothing to drive.
                foreach (var connection in live)
                {
                    connection.Tabs = null;
                    ForgetCommands(connection);
                }
            }
        }

        logger.LogInformation("Work of user {UserId} turned {State}.", userId, enabled ? "on" : "off");
        foreach (var connection in live)
        {
            await SendQuietlyAsync(userId, connection.Socket, AgentProtocol.WorkState(enabled), ct);
        }

        await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
    }

    public async Task<int> SleepAsync(Guid userId, CancellationToken ct)
    {
        var agents = _users.GetOrAdd(userId, _ => new UserAgents());
        lock (agents.Gate)
        {
            // From here on no connect of the user is accepted, whatever it read before.
            agents.Asleep = true;
            agents.SwitchStamp++;
            CancelDisconnectNotice(agents);
        }

        foreach (var (socket, entry) in _sockets.ToArray())
        {
            if (entry.UserId == userId)
            {
                await PutToSleepAsync(userId, socket, ct);
            }
        }

        // Under the queue lock replies are recorded under, so a reply racing this either lands first or is ignored.
        var cancelled = await UnderQueueLockAsync(userId, async () =>
        {
            lock (agents.Gate)
            {
                agents.Carrier = null;
                agents.InFlight = null;
            }

            await using var scope = scopes.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<ICancelPendingPromptsHandler>()
                .ExecuteAsync(ct, new CancelPendingPromptsRequest(userId))).Cancelled;
        }, ct);

        logger.LogInformation("The assistant of user {UserId} was put to sleep; {Count} prompt(s) cancelled.", userId, cancelled);
        await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
        return cancelled;
    }

    public async Task<bool> CancelPromptAsync(Guid userId, Guid promptId, CancellationToken ct)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return false;
        }

        // Decided under the queue lock replies and errors are recorded under, so the prompt is still in flight on
        // that connection at this moment; the frame itself goes out after the lock. If the turn ends meanwhile the
        // agent ignores a cancel for an id it already answered.
        var carrier = await UnderQueueLockAsync(userId, async () =>
        {
            IAgentSocket? socket;
            lock (agents.Gate)
            {
                socket = agents.InFlight?.Id == promptId && agents.Carrier is { CanCancel: true } current && agents.Live.Contains(current)
                    ? current.Socket
                    : null;
            }

            if (socket is null)
            {
                return null;
            }

            await using var scope = scopes.CreateAsyncScope();
            var inFlight = (await scope.ServiceProvider.GetRequiredService<IIsPromptInFlightHandler>()
                .ExecuteAsync(ct, new IsPromptInFlightRequest(userId, promptId))).InFlight;
            return inFlight ? socket : null;
        }, ct);

        if (carrier is null)
        {
            logger.LogInformation("Stop of prompt {PromptId} of user {UserId} ignored: not in flight on an agent that can cancel.", promptId, userId);
            return false;
        }

        logger.LogInformation("Asking the agent of user {UserId} to cancel prompt {PromptId}.", userId, promptId);
        await SendQuietlyAsync(userId, carrier, AgentProtocol.Cancel(promptId), ct);
        return true;
    }

    public Task WakeAsync(Guid userId, CancellationToken ct)
    {
        var agents = _users.GetOrAdd(userId, _ => new UserAgents());
        lock (agents.Gate)
        {
            agents.Asleep = false;
            agents.SwitchStamp++;
        }

        logger.LogInformation("The assistant of user {UserId} was woken.", userId);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Takes the socket out of the live set (it stops being current first, so nothing more goes out on it),
    /// then tells the agent to sleep and closes it.
    /// </summary>
    private async Task PutToSleepAsync(Guid userId, IAgentSocket socket, CancellationToken ct)
    {
        if (!_sockets.TryRemove(socket, out var entry))
        {
            return;
        }

        Remove(userId, entry.Connection);
        logger.LogInformation("Agent of user {UserId} on machine {Machine} sent to sleep.", userId, entry.Connection.Machine);
        await SendQuietlyAsync(userId, socket, AgentProtocol.Sleep(), ct);
        await CloseQuietlyAsync(socket, AgentCloseStatus.Normal, AsleepReason, ct);
    }

    /// <summary>
    /// Heartbeat: pings every agent (the agent answers pong, which refreshes last seen), re-checks each
    /// queue so a prompt stuck past the in-flight timeout is failed and the next one goes out, and
    /// forgets terminal commands no agent answered.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        foreach (var (userId, agents) in _users.ToArray())
        {
            List<Connection> live;
            lock (agents.Gate)
            {
                live = [.. agents.Live];
            }

            if (live.Count == 0)
            {
                continue;
            }

            foreach (var connection in live)
            {
                await SendQuietlyAsync(userId, connection.Socket, AgentProtocol.Ping(), ct);
            }

            await PumpAsync(userId, ct);
        }

        var now = time.GetUtcNow();
        foreach (var (id, command) in _commands.ToArray())
        {
            if (command.ExpiresAt <= now && _commands.TryRemove(id, out _))
            {
                command.Waiter?.TrySetResult(BridgeCommandResult.Failed("timeout"));
            }
        }

        // Last: a slow database here never delays the pings.
        await RedeliverRepliesAsync(ct);
    }

    private async Task RenameAsync(Guid userId, Connection connection, string machine, CancellationToken ct)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return;
        }

        List<Connection> replaced;
        bool resend;
        lock (agents.Gate)
        {
            if (!agents.Live.Contains(connection))
            {
                return;
            }

            replaced = TakeOver(agents, connection, machine);
            agents.Known[connection.Machine] = new KnownMachine(time.GetUtcNow(), connection.AgentVersion);
            connection.Machine = machine;
            resend = agents.Carrier is null && replaced.Count > 0;
        }

        await CloseReplacedAsync(replaced, ct);
        if (resend)
        {
            await PumpAsync(userId, ct);
        }

        await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
    }

    /// <summary>
    /// Removes the user's other live connections of <paramref name="machine"/> (the caller holds the lock).
    /// When one of them carried the in-flight prompt, the carrier is cleared so the prompt is sent again.
    /// </summary>
    private List<Connection> TakeOver(UserAgents agents, Connection newcomer, string machine)
    {
        var replaced = agents.Live.Where(c => c.Machine == machine && !ReferenceEquals(c, newcomer)).ToList();
        foreach (var old in replaced)
        {
            agents.Live.Remove(old);
            _sockets.TryRemove(old.Socket, out _);
            ForgetCommands(old);
            if (ReferenceEquals(agents.Carrier, old))
            {
                agents.Carrier = null;
            }
        }

        return replaced;
    }

    /// <summary>A gone connection can never answer its terminal commands, so they go with it.</summary>
    private void ForgetCommands(Connection connection)
    {
        foreach (var (id, command) in _commands.ToArray())
        {
            if (ReferenceEquals(command.Connection, connection) && _commands.TryRemove(id, out _))
            {
                command.Waiter?.TrySetResult(BridgeCommandResult.Failed("bridge_unavailable"));
            }
        }
    }

    private async Task CloseReplacedAsync(List<Connection> replaced, CancellationToken ct)
    {
        foreach (var old in replaced)
        {
            await CloseQuietlyAsync(old.Socket, AgentCloseStatus.PolicyViolation, ReplacedReason, ct);
        }
    }

    /// <summary>
    /// Takes a connection out of the live set. When it carried the in-flight prompt, another machine takes it
    /// (<see cref="Removal.Resend"/>) or, with none connected, the prompt is stranded until one connects
    /// (<see cref="Removal.Stranded"/>).
    /// </summary>
    private Removal Remove(Guid userId, Connection connection)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return Removal.None;
        }

        lock (agents.Gate)
        {
            if (!agents.Live.Remove(connection))
            {
                return Removal.None;
            }

            ForgetCommands(connection);
            agents.Known[connection.Machine] = new KnownMachine(time.GetUtcNow(), connection.AgentVersion);
            if (!ReferenceEquals(agents.Carrier, connection))
            {
                return Removal.None;
            }

            agents.Carrier = null;
            if (agents.Live.Count > 0)
            {
                return new Removal(Resend: true, Stranded: null);
            }

            return agents.InFlight is { } stranded && agents.DisconnectNoticeFor != stranded.Id
                ? new Removal(Resend: false, stranded)
                : Removal.None;
        }
    }

    private async Task AfterRemovalAsync(Guid userId, Removal removal, bool notify, CancellationToken ct)
    {
        if (removal.Resend)
        {
            await PumpAsync(userId, ct);
        }

        if (removal.Stranded is { } stranded && notify)
        {
            ScheduleDisconnectNotice(userId, stranded);
        }

        await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
    }

    /// <summary>
    /// After <see cref="DisconnectNoticeGrace"/>, unless an agent of the user connected, the assistant was put to sleep or
    /// the server is stopping meanwhile: when the prompt is still stranded (in flight, no agent connected) its indicator stops
    /// and the user gets <see cref="DisconnectedText"/>, once per prompt. Checked and stopped under the queue lock, so a
    /// reconnect's resend (which restarts the indicator under that lock) is never undone by a stale stop; the stop is
    /// bounded by <see cref="StopWorkingBound"/>, so the lock is never held for a slow chat app.
    /// </summary>
    private void ScheduleDisconnectNotice(Guid userId, PendingPrompt stranded)
    {
        if (Stopping.IsCancellationRequested || !_users.TryGetValue(userId, out var agents))
        {
            return;
        }

        CancellationTokenSource pending;
        lock (agents.Gate)
        {
            if (agents.Asleep)
            {
                return;
            }

            CancelDisconnectNotice(agents);
            pending = CancellationTokenSource.CreateLinkedTokenSource(Stopping);
            agents.PendingDisconnectNotice = pending;
        }

        var token = pending.Token;
        var grace = Task.Delay(DisconnectNoticeGrace, time, token);
        RunInBackground(async () =>
        {
            try
            {
                try
                {
                    await grace;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var tell = await UnderQueueLockAsync(userId, async () =>
                {
                    lock (agents.Gate)
                    {
                        if (token.IsCancellationRequested || agents.Asleep || agents.Live.Count > 0 || agents.Carrier is not null
                            || agents.InFlight?.Id != stranded.Id || agents.DisconnectNoticeFor == stranded.Id)
                        {
                            return false;
                        }

                        agents.DisconnectNoticeFor = stranded.Id;
                    }

                    // Nothing works on it until an agent connects: the indicator stops (it restarts when the prompt is sent again).
                    await StopWorkingBoundedAsync(stranded.Channel, stranded.ExternalChatId, stranded.Id);
                    return true;
                }, CancellationToken.None);

                if (tell)
                {
                    logger.LogInformation("Prompt {PromptId} of user {UserId} waits for an agent: the one carrying it disconnected.", stranded.Id, userId);
                    await NoticeAsync(userId, stranded.Channel, stranded.ExternalChatId, DisconnectedText, Stopping);
                }
            }
            finally
            {
                // Done or cancelled: forgotten here (only while still the user's current one), then disposed. A cancel only
                // ever reaches it through PendingDisconnectNotice under the gate, so nothing cancels it once it is disposed.
                lock (agents.Gate)
                {
                    if (ReferenceEquals(agents.PendingDisconnectNotice, pending))
                    {
                        agents.PendingDisconnectNotice = null;
                    }
                }

                pending.Dispose();
            }
        });
    }

    /// <summary>Drops a disconnect notice waiting out its grace; the caller holds the user's gate.</summary>
    private static void CancelDisconnectNotice(UserAgents agents)
    {
        agents.PendingDisconnectNotice?.Cancel();
        agents.PendingDisconnectNotice = null;
    }

    /// <summary>
    /// The reply is stored undelivered before it is sent, so a later reply never overtakes it. It is sent at once unless an
    /// earlier reply is still undelivered (then the heartbeat sends it after that one) or the heartbeat is already handing
    /// out this user's oldest one (it may be this very reply).
    /// </summary>
    /// <param name="machine">The machine of the connection that sent the reply: its Claude session is the one recorded.</param>
    private async Task HandleReplyAsync(Guid userId, string machine, AgentReplyFrame reply, CancellationToken ct)
    {
        // Under the queue lock, so two sockets answering the same prompt are recorded one after the other
        // and the handler's conditional transition lets only the first through.
        var recorded = await UnderQueueLockAsync(userId, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var answered = await scope.ServiceProvider.GetRequiredService<IRecordAgentReplyHandler>()
                .ExecuteAsync(ct, new RecordAgentReplyRequest(userId, reply.Id, reply.Text, reply.SessionId, reply.Tainted, machine));
            if (answered is not null)
            {
                ForgetInFlight(userId, reply.Id);
            }

            return answered;
        }, ct);

        if (recorded is null)
        {
            logger.LogWarning("Ignored a reply of the agent of user {UserId} to prompt {PromptId}: unknown or already answered.", userId, reply.Id);
            return;
        }

        await StopWorkingAsync(recorded.Channel, recorded.ExternalChatId, reply.Id, ct);
        if (recorded.Queued || !_redelivering.TryAdd(userId, 0))
        {
            // An earlier reply of the user is still undelivered, or being handed out: this one goes out after it, from the heartbeat.
            logger.LogInformation("Reply to prompt {PromptId} of user {UserId} waits behind an undelivered one.", reply.Id, userId);
            return;
        }

        try
        {
            var delivery = await DeliverAsync(userId, recorded.Channel, recorded.ExternalChatId, recorded.Text, quiet: false, ct);
            if (delivery == ChatDelivery.NotSent)
            {
                // Its failure was logged as a Warning just now; the heartbeat's attempts log at Debug.
                _warnedReplies.TryAdd(recorded.ReplyId, 0);
            }

            await RecordReplyDeliveryAsync(userId, recorded.ReplyId, recorded.ExternalChatId, delivery);
        }
        finally
        {
            _redelivering.TryRemove(userId, out _);
        }
    }

    /// <summary>
    /// Records how handing out a reply went: delivered; kept for <see cref="TickAsync"/> when it provably did not reach the
    /// chat; given up when it may have arrived (never twice: a reply cut off by cancellation or shutdown mid-request may be
    /// lost, but is never sent again). Recorded with its own short timeout, whatever the caller's cancellation.
    /// </summary>
    private async Task RecordReplyDeliveryAsync(Guid userId, Guid replyId, string externalChatId, ChatDelivery delivery)
    {
        var result = delivery switch
        {
            ChatDelivery.Delivered => ReplyDeliveryResult.Delivered,
            ChatDelivery.NotSent => ReplyDeliveryResult.NotSent,
            _ => ReplyDeliveryResult.Failed,
        };
        if (delivery == ChatDelivery.Delivered && _warnedReplies.TryRemove(replyId, out _))
        {
            logger.LogInformation("Reply {ReplyId} of user {UserId} reached chat {ChatId} after earlier failures.", replyId, userId, externalChatId);
        }
        else if (delivery == ChatDelivery.Failed)
        {
            _warnedReplies.TryRemove(replyId, out _);
        }

        try
        {
            using var timeout = new CancellationTokenSource(RecordTimeout, time);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRecordReplyDeliveryHandler>()
                .ExecuteAsync(timeout.Token, new RecordReplyDeliveryRequest(userId, replyId, result));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Recording the delivery of reply {ReplyId} of user {UserId} failed.", replyId, userId);
        }
    }

    /// <summary>
    /// Hands out, per user, the oldest undelivered reply (one attempt per user per tick, never two at once), in the
    /// background so a slow chat app never holds the heartbeat; replies too old are given up, logged, and their user told.
    /// While replies wait, their number and the oldest age are logged every <see cref="UndeliveredGaugeInterval"/>.
    /// </summary>
    private async Task RedeliverRepliesAsync(CancellationToken ct)
    {
        if (await UndeliveredAsync(userId: null, ct) is not { } undelivered)
        {
            return;
        }

        GiveUp(undelivered.Expired);
        var now = time.GetUtcNow();
        if (undelivered.Count == 0)
        {
            _lastGaugeAt = DateTimeOffset.MinValue;
        }
        else if (now - _lastGaugeAt >= UndeliveredGaugeInterval)
        {
            _lastGaugeAt = now;
            logger.LogInformation("{Count} undelivered repl(ies) waiting; the oldest for {Age}.", undelivered.Count, now - undelivered.OldestCreatedAt);
        }

        foreach (var user in undelivered.Next.Select(r => r.UserId).Distinct())
        {
            if (!_redelivering.TryAdd(user, 0))
            {
                continue;
            }

            RunInBackground(async () =>
            {
                try
                {
                    // Read again now the user is claimed: a reply sent at once meanwhile is not sent a second time.
                    if (await UndeliveredAsync(user, CancellationToken.None) is not { } fresh)
                    {
                        return;
                    }

                    GiveUp(fresh.Expired);
                    if (fresh.Next.FirstOrDefault() is not { } reply)
                    {
                        return;
                    }

                    // One warning per reply (on its first failure); later attempts during an outage are debug lines.
                    var warned = _warnedReplies.ContainsKey(reply.ReplyId);
                    var delivery = await DeliverAsync(reply.UserId, reply.Channel, reply.ExternalChatId, reply.Text, quiet: warned, Stopping);
                    if (delivery == ChatDelivery.NotSent)
                    {
                        _warnedReplies.TryAdd(reply.ReplyId, 0);
                    }

                    await RecordReplyDeliveryAsync(reply.UserId, reply.ReplyId, reply.ExternalChatId, delivery);
                }
                finally
                {
                    _redelivering.TryRemove(user, out _);
                }
            });
        }
    }

    private async Task<GetUndeliveredRepliesResponse?> UndeliveredAsync(Guid? userId, CancellationToken ct)
    {
        try
        {
            using var timeout = new CancellationTokenSource(RecordTimeout, time);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IGetUndeliveredRepliesHandler>()
                .ExecuteAsync(bounded.Token, new GetUndeliveredRepliesRequest(userId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reading undelivered replies failed.");
            return null;
        }
    }

    /// <summary>Replies given up for age: a warning each (no text), and one short best-effort notice to their user.</summary>
    private void GiveUp(IReadOnlyList<ExpiredReply> expired)
    {
        foreach (var reply in expired)
        {
            _warnedReplies.TryRemove(reply.ReplyId, out _);
            logger.LogWarning("Reply {ReplyId} of user {UserId} to chat {ChatId} on channel '{Channel}' could not be delivered for {MaxAge}; given up.",
                reply.ReplyId, reply.UserId, reply.ExternalChatId, reply.Channel, GetUndeliveredRepliesHandler.MaxAge);
            RunInBackground(() => DeliverAsync(reply.UserId, reply.Channel, reply.ExternalChatId, GivenUpText, quiet: true, Stopping));
        }
    }

    /// <summary>
    /// A server notice (stopped, failed, timed out, agent dropped): best-effort, sent once and never kept. It never overtakes
    /// a reply: while the user has an undelivered reply the notice is skipped (logged), since sending it now would show it
    /// before an answer the user has not seen yet.
    /// </summary>
    private async Task NoticeAsync(Guid userId, string channelName, string externalChatId, string text, CancellationToken ct)
    {
        if (await UndeliveredAsync(userId, CancellationToken.None) is { Count: > 0 })
        {
            logger.LogInformation("A notice to user {UserId} in chat {ChatId} was skipped: a reply to them is still undelivered.", userId, externalChatId);
            return;
        }

        await DeliverAsync(userId, channelName, externalChatId, text, quiet: false, ct);
    }

    private async Task HandleErrorAsync(Guid userId, Connection connection, AgentErrorFrame error, CancellationToken ct)
    {
        if (error.Message == SessionNotFoundErrorCode && await RequeueMissingSessionAsync(userId, connection, error.Id, ct))
        {
            return;
        }

        // Like a reply, an error is recorded against the machine of the connection that sent it.
        var machine = connection.Machine;

        var recorded = await UnderQueueLockAsync(userId, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var failed = await scope.ServiceProvider.GetRequiredService<IRecordAgentErrorHandler>()
                .ExecuteAsync(ct, new RecordAgentErrorRequest(userId, error.Id, error.Tainted, machine));
            if (failed is not null)
            {
                ForgetInFlight(userId, error.Id);
            }

            return failed;
        }, ct);

        if (recorded is null)
        {
            return;
        }

        var code = ErrorCodeOf(error.Message);
        if (code != error.Message)
        {
            logger.LogWarning(
                "Agent of user {UserId} sent an error that is not an msn code for prompt {PromptId} (truncated): {Message}",
                userId, error.Id, TruncateForLog(error.Message));
        }

        logger.LogInformation("Agent of user {UserId} failed prompt {PromptId}: {Code}.", userId, error.Id, code);
        await StopWorkingAsync(recorded.Channel, recorded.ExternalChatId, error.Id, ct);
        if (code == CancelledErrorCode)
        {
            // The user stopped it: not a failure to apologize for.
            await NoticeAsync(userId, recorded.Channel, recorded.ExternalChatId, CancelledText, ct);
            return;
        }

        await NoticeAsync(userId, recorded.Channel, recorded.ExternalChatId, AgentErrorText, ct);
        await ReactFailedAsync(recorded.Channel, recorded.ExternalChatId, recorded.ChannelMessageId, ct);
    }

    /// <summary>
    /// Records what the agent announced in <c>hello</c>. When it can cancel and already carries the in-flight prompt
    /// (sent on connect, before its <c>hello</c> arrived), the chat's indicator starts offering Stop.
    /// </summary>
    private async Task ApplyCapabilitiesAsync(Guid userId, Connection connection, IReadOnlyList<string> capabilities, CancellationToken ct)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return;
        }

        PendingPrompt? carried;
        lock (agents.Gate)
        {
            var couldCancel = connection.CanCancel;
            connection.Capabilities = capabilities;
            carried = !couldCancel && connection.CanCancel && ReferenceEquals(agents.Carrier, connection) ? agents.InFlight : null;
        }

        if (carried is not null)
        {
            await ShowWorkingAsync(userId, carried, canStop: true, ct);
        }
    }

    /// <summary>
    /// Shows which kind of tool Claude is using, only for the user's in-flight prompt and only when the frame comes
    /// from the connection carrying it; the chat gets a fixed label, never the tool name.
    /// </summary>
    private async Task HandleProgressAsync(Guid userId, Connection connection, AgentProgressFrame progress, CancellationToken ct)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return;
        }

        PendingPrompt? prompt;
        lock (agents.Gate)
        {
            prompt = ReferenceEquals(agents.Carrier, connection) && agents.InFlight?.Id == progress.Id ? agents.InFlight : null;
        }

        if (prompt is null || !_channels.TryGetValue(prompt.Channel, out var channel))
        {
            logger.LogDebug("Ignored a progress frame of the agent of user {UserId}: not the in-flight prompt of this connection.", userId);
            return;
        }

        try
        {
            await channel.ShowProgressAsync(prompt.ExternalChatId, prompt.Id, AgentProgressLabels.For(progress.Tool), ct);
        }
        catch (Exception ex) when (IsCourtesyFailure(ex, ct))
        {
            logger.LogWarning(ex, "Showing progress on channel '{Channel}' failed.", prompt.Channel);
        }
    }

    /// <summary>
    /// Requeues the in-flight prompt whose resumed session the agent did not find, but only one the hub sent with a session and
    /// marked for it, and only when the code comes from the connection carrying it: anything else is handled as an ordinary
    /// failure, so an agent can never make a prompt loop nor make the hub forget another machine's session. The session
    /// forgotten is the one of the machine the prompt went to, even if its connection was renamed since.
    /// </summary>
    private async Task<bool> RequeueMissingSessionAsync(Guid userId, Connection connection, Guid promptId, CancellationToken ct) =>
        await UnderQueueLockAsync(userId, async () =>
        {
            if (!_users.TryGetValue(userId, out var agents))
            {
                return false;
            }

            string machine;
            lock (agents.Gate)
            {
                if (agents.InFlight is not { RequeueOnMissingSession: true, SessionId: not null } inFlight || inFlight.Id != promptId
                    || !ReferenceEquals(agents.Carrier, connection) || agents.InFlightMachine is not { } inFlightMachine)
                {
                    return false;
                }

                machine = inFlightMachine;
            }

            await using var scope = scopes.CreateAsyncScope();
            if (!await scope.ServiceProvider.GetRequiredService<IRequeueMissingSessionHandler>()
                    .ExecuteAsync(ct, new RequeueMissingSessionRequest(userId, promptId, machine)))
            {
                return false;
            }

            ForgetInFlight(userId, promptId);
            logger.LogInformation("The session of prompt {PromptId} of user {UserId} was missing on its machine; the prompt goes out again.", promptId, userId);
            return true;
        }, ct);

    /// <summary>The prompt was answered, failed or timed out: its progress frames and Stop no longer apply.</summary>
    private void ForgetInFlight(Guid userId, Guid promptId)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return;
        }

        lock (agents.Gate)
        {
            if (agents.InFlight?.Id == promptId)
            {
                agents.InFlight = null;
            }
        }
    }

    /// <summary>Only the connection a command went out on may answer it; anything else is an echo nobody asked for.</summary>
    private async Task HandleBridgeResultAsync(Guid userId, Connection connection, AgentBridgeResultFrame result, CancellationToken ct)
    {
        if (!_commands.TryGetValue(result.Id, out var command) || command.UserId != userId || !ReferenceEquals(command.Connection, connection)
            || !_commands.TryRemove(result.Id, out _))
        {
            return;
        }

        if (command.Waiter is { } waiter)
        {
            waiter.TrySetResult(new BridgeCommandResult(BridgeCommandOutcome.Sent, result.Ok, result.Error, result.Path, result.TabId, result.Exists, result.Text, result.Update, result.Target));
            return;
        }

        if (!result.Ok)
        {
            logger.LogInformation("Terminal command {Kind} of user {UserId} failed: {Error}.", command.Kind, userId, result.Error);
            await RaiseAsync(e => e.CommandFailedAsync(userId, new BridgeCommandFailed(connection.Machine, command.TabId, command.Kind, result.Error ?? "internal"), ct));
        }
    }

    /// <summary>
    /// Sends the next prompt if none is in flight. Runs under the user's queue lock (shared with reply and
    /// error recording) so two triggers never claim twice. Whether the in-flight prompt lost its
    /// connection is decided here, under that lock: deciding it before would race a pump that claimed a
    /// prompt and has not set its carrier yet, and that prompt would go out twice. The target machine is
    /// picked before the claim, because the prompt carries that machine's own Claude session (and, for an
    /// agent that takes context, the conversation's context); a resend to another machine claims again.
    /// </summary>
    private async Task PumpAsync(Guid userId, CancellationToken ct)
    {
        var gate = _pumpLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!_users.TryGetValue(userId, out var agents))
            {
                return;
            }

            // A target that leaves between the pick and the send gives its claim back; the next pick is among those still live.
            for (var attempt = 0; attempt < MaxPumpAttempts && await PumpOnceAsync(userId, agents, ct); attempt++)
            {
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // One user's failing queue (database, a bug) must never stop the heartbeat, a connect or another user's pump; the
            // next trigger tries again. Only the type is logged: no message or prompt text.
            logger.LogError("The queue of user {UserId} could not be pumped ({Error}).", userId, ex.GetType().Name);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>How many times one pump picks a target again after the picked one left before the send.</summary>
    private const int MaxPumpAttempts = 3;

    /// <summary>One pick, claim and send; true when the picked target left before the send and the claim was given back.</summary>
    private async Task<bool> PumpOnceAsync(Guid userId, UserAgents agents, CancellationToken ct)
    {
        string? selectedMachine;
        await using (var scope = scopes.CreateAsyncScope())
        {
            selectedMachine = (await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>()
                .ExecuteAsync(ct, new GetSelectionRequest(userId))).Machine;
        }

        bool reconnected;
        Connection target;
        lock (agents.Gate)
        {
            if (agents.Live.Count == 0)
            {
                return false;
            }

            // Whatever was in flight went out on a connection that is gone; the agent expects it again.
            reconnected = agents.Carrier is null || !agents.Live.Contains(agents.Carrier);
            if (reconnected)
            {
                agents.Carrier = null;
            }

            target = agents.Live.FirstOrDefault(c => c.Machine == selectedMachine) ?? agents.Live[0];
        }

        GetNextPendingPromptResponse next;
        await using (var scope = scopes.CreateAsyncScope())
        {
            next = await scope.ServiceProvider.GetRequiredService<IGetNextPendingPromptHandler>()
                .ExecuteAsync(ct, new GetNextPendingPromptRequest(userId, reconnected, target.Machine, target.WantsContext));
        }

        foreach (var failed in next.TimedOut)
        {
            ForgetInFlight(userId, failed.Id);
            logger.LogWarning("Prompt {PromptId} of user {UserId} timed out in flight.", failed.Id, userId);
            // A notice: off the queue lock and the heartbeat, so a slow chat app holds up nobody.
            RunInBackground(async () =>
            {
                await StopWorkingAsync(failed.Channel, failed.ExternalChatId, failed.Id, Stopping);
                await NoticeAsync(userId, failed.Channel, failed.ExternalChatId, TimedOutText, Stopping);
                await ReactFailedAsync(failed.Channel, failed.ExternalChatId, failed.ChannelMessageId, Stopping);
            });
        }

        if (next.Prompt is not { } prompt)
        {
            return false;
        }

        // The target is made the carrier only while it is still live; if it leaves right after, its removal clears
        // the carrier and triggers a pump that claims the prompt again for another machine.
        bool stillLive;
        bool canStop;
        lock (agents.Gate)
        {
            stillLive = agents.Live.Contains(target);
            agents.Carrier = stillLive ? target : null;
            agents.InFlight = stillLive ? prompt : null;
            agents.InFlightMachine = stillLive ? target.Machine : null;
            canStop = stillLive && target.CanCancel;
        }

        if (!stillLive)
        {
            // The target left meanwhile: the claim goes back to the queue and is claimed again for a machine that is still
            // live, with that machine's session.
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IReleasePromptHandler>()
                .ExecuteAsync(ct, new ReleasePromptRequest(userId, prompt.Id));
            return true;
        }

        // A failed send leaves the prompt in flight; the next connection sends it again. Context fields exist only for an
        // agent that announced the capability (the handler builds none otherwise), so older agents get the frame as before.
        await SendQuietlyAsync(userId, target.Socket, AgentProtocol.Prompt(prompt.Id, prompt.ConversationId, prompt.Text, prompt.SessionId,
            prompt.SessionTainted, prompt.Context, prompt.CatchUp, prompt.SummaryDue, prompt.RequeueOnMissingSession), ct);
        await ShowWorkingAsync(userId, prompt, canStop, ct);
        return false;
    }

    private bool IsWorkOn(Guid userId)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return true;
        }

        lock (agents.Gate)
        {
            return agents.WorkEnabled && !agents.Asleep;
        }
    }

    private async Task<GetSelectionResponse> SelectionAsync(Guid userId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>().ExecuteAsync(ct, new GetSelectionRequest(userId));
    }

    /// <summary>Runs <paramref name="work"/> under the user's queue lock, the one <see cref="PumpAsync"/> holds.</summary>
    private async Task<T> UnderQueueLockAsync<T>(Guid userId, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _pumpLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }

    private List<Connection> LiveConnections(Guid userId)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return [];
        }

        lock (agents.Gate)
        {
            return [.. agents.Live];
        }
    }

    /// <summary>
    /// Hands news of a terminal update to <see cref="ITerminalUpdateNotices"/>, which shows it only for an update the user confirmed
    /// on that machine and terminal. Resolved per event, since its implementation depends on this relay.
    /// </summary>
    private async Task NotifyTerminalUpdateAsync(Guid userId, BridgeTerminalUpdated update, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<ITerminalUpdateNotices>() is { } notices)
            {
                await notices.TerminalUpdatedAsync(userId, update, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Telling user {UserId} about a terminal update failed.", userId);
        }
    }

    /// <summary>Tells the chat channels; a failing listener is logged and never breaks the agent connection.</summary>
    private async Task RaiseAsync(Func<IWorkspaceEvents, Task> raise)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            foreach (var listener in scope.ServiceProvider.GetServices<IWorkspaceEvents>())
            {
                await raise(listener);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A workspace event listener failed.");
        }
    }

    /// <summary>
    /// Hands a text to its chat; a failure is logged with the user and chat (never the text), as a Warning unless
    /// <paramref name="quiet"/> (then Debug). Never throws: anything thrown (the caller's cancellation included) counts as
    /// <see cref="ChatDelivery.Failed"/>, since the text may have arrived.
    /// </summary>
    private async Task<ChatDelivery> DeliverAsync(Guid userId, string channelName, string externalChatId, string text, bool quiet, CancellationToken ct)
    {
        if (!_channels.TryGetValue(channelName, out var channel))
        {
            logger.LogWarning("No chat channel '{Channel}' is configured; a message to user {UserId} could not be delivered.", channelName, userId);
            return ChatDelivery.Failed;
        }

        ChatDelivery delivery;
        try
        {
            delivery = await channel.DeliverAsync(externalChatId, text, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Delivering a message to user {UserId} in chat {ChatId} on channel '{Channel}' failed.", userId, externalChatId, channelName);
            return ChatDelivery.Failed;
        }

        if (delivery != ChatDelivery.Delivered)
        {
            logger.Log(quiet ? LogLevel.Debug : LogLevel.Warning,
                "Delivering a message to user {UserId} in chat {ChatId} on channel '{Channel}' failed ({Outcome}).", userId, externalChatId, channelName, delivery);
        }

        return delivery;
    }

    /// <summary>Ends the chat's indicator, waiting at most <see cref="StopWorkingBound"/> (callers hold the queue lock).</summary>
    private async Task StopWorkingBoundedAsync(string channelName, string externalChatId, Guid promptId)
    {
        try
        {
            await StopWorkingAsync(channelName, externalChatId, promptId, CancellationToken.None).WaitAsync(StopWorkingBound, time);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Stopping the working indicator on channel '{Channel}' took longer than {Bound}; moving on.", channelName, StopWorkingBound);
        }
    }

    /// <summary>
    /// Runs a notice or redelivery off the caller's path, tracked for <see cref="WhenIdleAsync"/>; its failures are logged.
    /// </summary>
    private void RunInBackground(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
            {
                // The server is stopping.
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A background chat notice or redelivery failed.");
            }
        });
        lock (_background)
        {
            _background.RemoveAll(t => t.IsCompleted);
            _background.Add(task);
        }
    }

    /// <summary>Completes once every notice and redelivery started so far has finished; for tests and shutdown.</summary>
    public Task WhenIdleAsync()
    {
        lock (_background)
        {
            return Task.WhenAll(_background.ToArray());
        }
    }

    /// <summary>The chat shows the assistant is working on the prompt just sent; a courtesy, so a failure is only logged.</summary>
    private async Task ShowWorkingAsync(Guid userId, PendingPrompt prompt, bool canStop, CancellationToken ct)
    {
        if (!_channels.TryGetValue(prompt.Channel, out var channel))
        {
            return;
        }

        try
        {
            await channel.ShowWorkingAsync(userId, prompt.Id, prompt.ExternalChatId, canStop, ct);
        }
        catch (Exception ex) when (IsCourtesyFailure(ex, ct))
        {
            logger.LogWarning(ex, "Showing the working indicator on channel '{Channel}' failed.", prompt.Channel);
        }
    }

    /// <summary>Ends the chat's working indicator before an answer goes out; a failure is only logged.</summary>
    private async Task StopWorkingAsync(string channelName, string externalChatId, Guid promptId, CancellationToken ct)
    {
        if (!_channels.TryGetValue(channelName, out var channel))
        {
            return;
        }

        try
        {
            await channel.StopWorkingAsync(externalChatId, promptId, ct);
        }
        catch (Exception ex) when (IsCourtesyFailure(ex, ct))
        {
            logger.LogWarning(ex, "Stopping the working indicator on channel '{Channel}' failed.", channelName);
        }
    }

    /// <summary>Marks the user's message of a failed prompt with <see cref="FailedReaction"/>; a courtesy, never failing the caller.</summary>
    private async Task ReactFailedAsync(string channelName, string externalChatId, string? channelMessageId, CancellationToken ct)
    {
        if (channelMessageId is null || !_channels.TryGetValue(channelName, out var channel))
        {
            return;
        }

        try
        {
            await channel.ReactAsync(externalChatId, channelMessageId, FailedReaction, ct);
        }
        catch (Exception ex) when (IsCourtesyFailure(ex, ct))
        {
            logger.LogWarning(ex, "Reacting on a failed prompt's message on channel '{Channel}' failed.", channelName);
        }
    }

    /// <summary>
    /// A courtesy call (indicator, progress, reaction) failed in a way that must not reach the delivery path: any
    /// exception, including a timeout surfacing as <see cref="OperationCanceledException"/> while the caller's
    /// <paramref name="ct"/> is not cancelled. Only a real cancellation of the caller propagates.
    /// </summary>
    private static bool IsCourtesyFailure(Exception ex, CancellationToken ct) =>
        ex is not OperationCanceledException || !ct.IsCancellationRequested;

    private void Touch(Guid userId, Connection connection, string? agentVersion)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return;
        }

        lock (agents.Gate)
        {
            connection.LastSeenAt = time.GetUtcNow();
            connection.AgentVersion = agentVersion ?? connection.AgentVersion;
        }
    }

    private async Task SendQuietlyAsync(Guid userId, IAgentSocket socket, string json, CancellationToken ct)
    {
        try
        {
            await socket.SendAsync(json, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The receive loop sees the broken socket and disconnects it.
            logger.LogWarning(ex, "Sending to the agent of user {UserId} failed.", userId);
        }
    }

    private async Task CloseQuietlyAsync(IAgentSocket socket, AgentCloseStatus status, string reason, CancellationToken ct)
    {
        try
        {
            await socket.CloseAsync(status, reason, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Closing an agent connection failed.");
        }
    }

    /// <summary>
    /// The agent's error code if it looks like one (<c>msn</c> + ASCII letters, short), else
    /// <see cref="FallbackErrorCode"/>. The agent is outside the server's trust boundary: whatever it puts
    /// in <c>message</c> must not reach storage, chat or logs as free text.
    /// </summary>
    public static string ErrorCodeOf(string? message) =>
        message is { Length: > 3 and <= MaxErrorCodeLength }
        && message.StartsWith("msn", StringComparison.Ordinal)
        && !message.AsSpan(3).ContainsAnyExcept(AsciiLetters)
            ? message
            : FallbackErrorCode;

    private static readonly System.Buffers.SearchValues<char> AsciiLetters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private static string TruncateForLog(string? text) =>
        text is null ? string.Empty : text.Length <= MaxLoggedErrorLength ? text : text[..MaxLoggedErrorLength] + "...";

    /// <summary>One live agent socket. Mutable fields change under the owning <see cref="UserAgents.Gate"/>.</summary>
    private sealed class Connection(IAgentSocket socket, Guid tokenId, string machine, DateTimeOffset connectedAt)
    {
        public IAgentSocket Socket { get; } = socket;
        public Guid TokenId { get; } = tokenId;
        public string Machine { get; set; } = machine;
        public DateTimeOffset LastSeenAt { get; set; } = connectedAt;
        public string? AgentVersion { get; set; }

        /// <summary>Null until the agent reports a terminal on this connection.</summary>
        public IReadOnlyList<BridgeTab>? Tabs { get; set; }

        /// <summary>The known capabilities of the agent's last <c>hello</c>; none until one arrives.</summary>
        public IReadOnlyList<string> Capabilities { get; set; } = [];

        public bool CanCancel => Capabilities.Contains(AgentProtocol.CancelCapability);

        /// <summary>The agent takes the conversation's context with its prompts (agent 0.7.0).</summary>
        public bool WantsContext => Capabilities.Contains(AgentProtocol.ContextCapability);

        /// <summary>The agent can say which terminal an update goes to and ask it to update (agent 0.7.0).</summary>
        public bool CanUpdateTerminal => Capabilities.Contains(AgentProtocol.TerminalUpdateCapability);
    }

    private sealed class UserAgents
    {
        public Lock Gate { get; } = new();

        /// <summary>In connection order, at most one per machine name.</summary>
        public List<Connection> Live { get; } = [];

        /// <summary>Machines seen since the server started, for showing them offline.</summary>
        public Dictionary<string, KnownMachine> Known { get; } = new(StringComparer.Ordinal);

        /// <summary>The connection the in-flight prompt went out on; null when unknown (then it is sent again).</summary>
        public Connection? Carrier { get; set; }

        /// <summary>
        /// The prompt last sent to <see cref="Carrier"/>, until it is answered, failed or timed out; set and cleared under
        /// the queue lock. Only progress and Stop for this prompt are accepted.
        /// </summary>
        public PendingPrompt? InFlight { get; set; }

        /// <summary>The machine <see cref="InFlight"/> went out to, as named when it was sent.</summary>
        public string? InFlightMachine { get; set; }

        /// <summary>The prompt the user was last told is waiting for a reconnect, so a flapping agent never repeats the notice.</summary>
        public Guid? DisconnectNoticeFor { get; set; }

        /// <summary>A disconnect notice waiting out its grace; cancelled when an agent connects or the assistant sleeps.</summary>
        public CancellationTokenSource? PendingDisconnectNotice { get; set; }

        /// <summary>The user's Work switch as last read on a connect or set by <see cref="SetWorkEnabledAsync"/>.</summary>
        public bool WorkEnabled { get; set; } = true;

        /// <summary>Whether the assistant is asleep, as last read on a connect or set by <see cref="SleepAsync"/> / <see cref="WakeAsync"/>.</summary>
        public bool Asleep { get; set; }

        /// <summary>Bumped by every switch change, so a connect knows whether the switches it read are still current.</summary>
        public long SwitchStamp { get; set; }
    }

    private sealed record KnownMachine(DateTimeOffset LastSeenAt, string? AgentVersion);

    /// <param name="Resend">The removed connection carried the in-flight prompt and another live one can take it.</param>
    /// <param name="Stranded">The in-flight prompt that no live connection can take, when the user is to be told so.</param>
    private sealed record Removal(bool Resend, PendingPrompt? Stranded)
    {
        public static Removal None { get; } = new(false, null);
    }

    /// <param name="Waiter">Set when a caller waits for the answer (<see cref="RequestAsync"/>); then the result goes to it instead of the chat.</param>
    private sealed record PendingCommand(
        Guid UserId,
        Connection Connection,
        BridgeCommandKind Kind,
        string TabId,
        DateTimeOffset ExpiresAt,
        TaskCompletionSource<BridgeCommandResult>? Waiter);
}

/// <summary>The user's switches as read from storage before a connect, with the hub's switch stamp of that moment.</summary>
public sealed record AgentSwitches(bool Asleep, bool WorkEnabled, long Stamp);
