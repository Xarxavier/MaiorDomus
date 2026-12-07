using System.Collections.Concurrent;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.CancelPendingPrompts;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.IsPromptInFlight;
using Maiordomus.Application.Features.Conversations.RecordAgentError;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.ReleasePrompt;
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
    ILogger<AgentHub> logger) : IAgentRelay
{
    public const string ReplacedReason = "Replaced by a newer agent connection";
    public const string RevokedReason = "Token revoked";
    public const string AsleepReason = "Assistant asleep";
    public const string TimedOutText = "Your agent did not answer within 10 minutes, so I stopped waiting. Please send your message again.";
    public const string FallbackErrorCode = "msnAgentClaudeFailed";
    public const int MaxErrorCodeLength = 64;
    public const int MaxLoggedErrorLength = 200;
    public const string AgentErrorText = "Your agent could not answer this message. Please try again.";

    /// <summary>The agent's error for a prompt the user stopped; it gets <see cref="CancelledText"/> and no sad reaction.</summary>
    public const string CancelledErrorCode = "msnAgentClaudeCancelled";
    public const string CancelledText = "⏹ Stopped. Send a new message whenever you like.";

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
            var live = agents.Live.Select(c => new MachinePresence(c.Machine, true, c.LastSeenAt, c.AgentVersion, c.Tabs is not null, c.Tabs ?? []));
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

    /// <summary>
    /// Registers a new agent connection and tells it the user's Work switch. The switches read before take effect
    /// before the connection is live, unless a switch changed since that read (the hub's own values are then
    /// newer). Returns false when the user's assistant is asleep: the agent got <c>sleep</c>, its socket is
    /// closed and it never was live.
    /// </summary>
    public async Task<bool> ConnectAsync(Guid userId, Guid tokenId, string? machine, IAgentSocket socket, AgentSwitches switches, CancellationToken ct)
    {
        var agents = _users.GetOrAdd(userId, _ => new UserAgents());
        var connection = new Connection(socket, tokenId, BridgeRules.MachineNameOrDefault(machine), time.GetUtcNow());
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

        var resend = Remove(userId, entry.Connection);
        logger.LogInformation("Agent of user {UserId} on machine {Machine} disconnected.", userId, entry.Connection.Machine);
        await AfterRemovalAsync(userId, resend, CancellationToken.None);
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
                await HandleReplyAsync(userId, reply, ct);
                await PumpAsync(userId, ct);
                break;
            case AgentErrorFrame error:
                await HandleErrorAsync(userId, error, ct);
                await PumpAsync(userId, ct);
                break;
            case AgentProgressFrame progress:
                await HandleProgressAsync(userId, connection, progress, ct);
                break;
            case AgentBridgeTabsFrame or AgentBridgeTurnFinishedFrame or AgentBridgeNeedsYouFrame or AgentBridgeSendDroppedFrame when !IsWorkOn(userId):
                // Work is off: whatever a terminal still reports (sent before the agent stopped it) is dropped.
                break;
            case AgentBridgeTabsFrame tabs:
                connection.Tabs = tabs.Available ? tabs.Tabs : null;
                await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
                break;
            case AgentBridgeTurnFinishedFrame turn:
                await RaiseAsync(e => e.TurnFinishedAsync(userId, new BridgeTurnFinished(connection.Machine, turn.TabId, turn.Title, turn.DurationMs, turn.Text), ct));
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

            var resend = Remove(entry.UserId, entry.Connection);
            logger.LogInformation("Agent of user {UserId} disconnected: its token was revoked.", entry.UserId);
            await CloseQuietlyAsync(socket, AgentCloseStatus.Normal, RevokedReason, ct);
            await AfterRemovalAsync(entry.UserId, resend, ct);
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

    /// <summary>Takes a connection out of the live set; true when it carried the in-flight prompt and another machine can take it.</summary>
    private bool Remove(Guid userId, Connection connection)
    {
        if (!_users.TryGetValue(userId, out var agents))
        {
            return false;
        }

        lock (agents.Gate)
        {
            if (!agents.Live.Remove(connection))
            {
                return false;
            }

            ForgetCommands(connection);
            agents.Known[connection.Machine] = new KnownMachine(time.GetUtcNow(), connection.AgentVersion);
            if (!ReferenceEquals(agents.Carrier, connection))
            {
                return false;
            }

            agents.Carrier = null;
            return agents.Live.Count > 0;
        }
    }

    private async Task AfterRemovalAsync(Guid userId, bool resend, CancellationToken ct)
    {
        if (resend)
        {
            await PumpAsync(userId, ct);
        }

        await RaiseAsync(e => e.MachinesChangedAsync(userId, ct));
    }

    private async Task HandleReplyAsync(Guid userId, AgentReplyFrame reply, CancellationToken ct)
    {
        // Under the queue lock, so two sockets answering the same prompt are recorded one after the other
        // and the handler's conditional transition lets only the first through.
        var recorded = await UnderQueueLockAsync(userId, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var answered = await scope.ServiceProvider.GetRequiredService<IRecordAgentReplyHandler>()
                .ExecuteAsync(ct, new RecordAgentReplyRequest(userId, reply.Id, reply.Text, reply.SessionId, reply.Tainted));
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
        await DeliverAsync(recorded.Channel, recorded.ExternalChatId, recorded.Text, ct);
    }

    private async Task HandleErrorAsync(Guid userId, AgentErrorFrame error, CancellationToken ct)
    {
        var recorded = await UnderQueueLockAsync(userId, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var failed = await scope.ServiceProvider.GetRequiredService<IRecordAgentErrorHandler>()
                .ExecuteAsync(ct, new RecordAgentErrorRequest(userId, error.Id, error.Tainted));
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
            await DeliverAsync(recorded.Channel, recorded.ExternalChatId, CancelledText, ct);
            return;
        }

        await DeliverAsync(recorded.Channel, recorded.ExternalChatId, AgentErrorText, ct);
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
            waiter.TrySetResult(new BridgeCommandResult(BridgeCommandOutcome.Sent, result.Ok, result.Error, result.Path, result.TabId, result.Exists, result.Text));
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
    /// prompt and has not set its carrier yet, and that prompt would go out twice.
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

            bool reconnected;
            lock (agents.Gate)
            {
                if (agents.Live.Count == 0)
                {
                    return;
                }

                // Whatever was in flight went out on a connection that is gone; the agent expects it again.
                reconnected = agents.Carrier is null || !agents.Live.Contains(agents.Carrier);
                if (reconnected)
                {
                    agents.Carrier = null;
                }
            }

            GetNextPendingPromptResponse next;
            string? selectedMachine;
            await using (var scope = scopes.CreateAsyncScope())
            {
                selectedMachine = (await scope.ServiceProvider.GetRequiredService<IGetSelectionHandler>()
                    .ExecuteAsync(ct, new GetSelectionRequest(userId))).Machine;
                next = await scope.ServiceProvider.GetRequiredService<IGetNextPendingPromptHandler>()
                    .ExecuteAsync(ct, new GetNextPendingPromptRequest(userId, reconnected));
            }

            foreach (var failed in next.TimedOut)
            {
                ForgetInFlight(userId, failed.Id);
                logger.LogWarning("Prompt {PromptId} of user {UserId} timed out in flight.", failed.Id, userId);
                await StopWorkingAsync(failed.Channel, failed.ExternalChatId, failed.Id, ct);
                await DeliverAsync(failed.Channel, failed.ExternalChatId, TimedOutText, ct);
                await ReactFailedAsync(failed.Channel, failed.ExternalChatId, failed.ChannelMessageId, ct);
            }

            if (next.Prompt is not { } prompt)
            {
                return;
            }

            // The target is picked among the live connections and made the carrier in one step, so it is
            // live at that moment; if it leaves right after, its removal clears the carrier and triggers a
            // pump that sends the prompt again.
            Connection? target;
            bool canStop;
            lock (agents.Gate)
            {
                target = agents.Live.FirstOrDefault(c => c.Machine == selectedMachine) ?? agents.Live.FirstOrDefault();
                agents.Carrier = target;
                agents.InFlight = target is null ? null : prompt;
                canStop = target?.CanCancel ?? false;
            }

            if (target is null)
            {
                // Every agent left meanwhile: the claim goes back to the queue for the next connection.
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IReleasePromptHandler>()
                    .ExecuteAsync(ct, new ReleasePromptRequest(userId, prompt.Id));
                return;
            }

            // A failed send leaves the prompt in flight; the next connection sends it again.
            await SendQuietlyAsync(userId, target.Socket, AgentProtocol.Prompt(prompt.Id, prompt.ConversationId, prompt.Text, prompt.SessionId, prompt.SessionTainted), ct);
            await ShowWorkingAsync(userId, prompt, canStop, ct);
        }
        finally
        {
            gate.Release();
        }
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

    private async Task DeliverAsync(string channelName, string externalChatId, string text, CancellationToken ct)
    {
        if (!_channels.TryGetValue(channelName, out var channel))
        {
            logger.LogWarning("No chat channel '{Channel}' is configured; a message could not be delivered.", channelName);
            return;
        }

        if (!await channel.SendAsync(externalChatId, text, ct))
        {
            logger.LogWarning("Delivering a message on channel '{Channel}' failed.", channelName);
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

        /// <summary>The user's Work switch as last read on a connect or set by <see cref="SetWorkEnabledAsync"/>.</summary>
        public bool WorkEnabled { get; set; } = true;

        /// <summary>Whether the assistant is asleep, as last read on a connect or set by <see cref="SleepAsync"/> / <see cref="WakeAsync"/>.</summary>
        public bool Asleep { get; set; }

        /// <summary>Bumped by every switch change, so a connect knows whether the switches it read are still current.</summary>
        public long SwitchStamp { get; set; }
    }

    private sealed record KnownMachine(DateTimeOffset LastSeenAt, string? AgentVersion);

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
