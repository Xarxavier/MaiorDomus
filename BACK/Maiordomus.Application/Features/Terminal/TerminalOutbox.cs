using System.Collections.Concurrent;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Application.Features.Terminal;

public enum TerminalCancelOutcome
{
    Cancelled,

    /// <summary>Cancelled, but an earlier attempt may already have typed it into the tab (a timeout, or typed without Enter).</summary>
    CancelledMayBeTyped,

    /// <summary>It is being typed right now: too late to cancel.</summary>
    BeingSent,

    /// <summary>Not the user's, or not waiting any more.</summary>
    NotWaiting,
}

/// <summary>
/// The delivery outbox for chat text going into the user's terminal tabs. Every send is stored first
/// (<see cref="TerminalDelivery"/>) and typed in by the outbox, so it reaches Claude eventually: when the machine is
/// offline, the terminal is not running, the tab is gone or busy with a prompt, the text waits and the user is told why;
/// it goes out when the agent reconnects, the terminal comes back, the tab turns idle or working, a turn finishes,
/// or the periodic sweep (<see cref="SweepAsync"/>) retries it with backoff. Texts for one tab go strictly in order:
/// a later one never overtakes an earlier one that is still waiting.
/// </summary>
/// <remarks>
/// <para>At most once: the delivery id goes with <c>send_text</c>. A terminal that advertises delivery ids types a
/// repeated id only once, so a <c>timeout</c> (the text may or may not have been typed) is retried with the same id, on
/// the same tab only (a restarted terminal does not remember the ids of the old one); with any other terminal, or on
/// another tab, a text that may have been typed is never sent again on its own: the user decides (<see cref="ResendAsync"/>).</para>
/// <para>Retention: a text is deleted <see cref="Retention"/> after it was delivered, cancelled, expired or failed (long
/// enough to attribute a late <c>send_dropped</c>); rows also go with their user (<c>ON DELETE CASCADE</c>).</para>
/// <para>A singleton. Rows are always read and written with the user's id, so one user's events, sweeps or buttons never
/// reach another user's texts. Sends to one tab are serialized in this process, and status changes are conditional on the
/// status read (a concurrency token), so two pumps never send one text twice.</para>
/// </remarks>
public sealed class TerminalOutbox(IAgentRelay relay, IServiceScopeFactory scopes, TimeProvider time, ILogger<TerminalOutbox> logger)
{
    /// <summary>A text not delivered within this time expires, and the user is told.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    /// <summary>The agent gives the terminal 10 seconds to answer; this leaves room for its answer.</summary>
    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A delivery still <c>sending</c> after this long lost its answer (a server restart): it is treated as a timeout.</summary>
    public static readonly TimeSpan StaleSending = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(10);

    /// <summary>Texts waiting per user; more are refused, so a runaway chat cannot fill the table.</summary>
    public const int MaxActivePerUser = 100;

    /// <summary>How long after a delivery a <c>send_dropped</c> without delivery id is attributed to it.</summary>
    public static readonly TimeSpan DroppedWindow = TimeSpan.FromMinutes(2);

    /// <summary>How long a finished text (delivered, cancelled, expired, failed) is kept before it is deleted.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

    /// <summary>
    /// After a text is typed, the next one for that tab waits this long (or for the next tab list), so it is not typed into
    /// a prompt the previous one just opened.
    /// </summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(1500);

    private readonly ConcurrentDictionary<(Guid UserId, string Machine, string TabId), SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _userLocks = new();

    /// <summary>Per tab with waiting text, what made it ready last time, so a tab list only triggers a send when that changed.</summary>
    private readonly ConcurrentDictionary<(Guid UserId, string Machine, string TabId), string> _seen = new();

    /// <summary>Per tab, until when the next text waits after a delivery (<see cref="SettleDelay"/>).</summary>
    private readonly ConcurrentDictionary<(Guid UserId, string Machine, string TabId), DateTimeOffset> _settle = new();

    private readonly ConcurrentDictionary<(Guid UserId, string Machine, string TabId), ITimer> _timers = new();

    private readonly Lock _workGate = new();
    private readonly List<Task> _work = [];

    /// <summary>Set by a chat adapter that builds the outbox itself (tests); otherwise resolved per use from the container.</summary>
    public ITerminalDeliveryNotices? Notices { get; set; }

    /// <summary>True when an attempt may already have typed the text (no answer, or typed without Enter): it is never sent again on its own elsewhere.</summary>
    public static bool MayHaveBeenTyped(TerminalDelivery delivery) => delivery.Status == TerminalDeliveryStatus.Sending || delivery.Uncertain;

    /// <summary>
    /// Stores <paramref name="text"/> (already normalized and checked by the caller) for a tab and starts delivering it in
    /// the background. Null when the user already has <see cref="MaxActivePerUser"/> texts waiting.
    /// </summary>
    public async Task<TerminalDelivery?> EnqueueAsync(Guid userId, string machine, string tabId, string? projectKey, string text, CancellationToken ct)
    {
        var delivery = await StoreAsync(userId, machine, tabId, projectKey, text, ct);
        if (delivery is not null)
        {
            Run(() => PumpAsync(userId, machine, tabId, force: true));
        }

        return delivery;
    }

    /// <summary>Like <see cref="EnqueueAsync"/>, but makes the first attempt before returning; the result is the delivery as it stands then.</summary>
    public async Task<TerminalDelivery?> SendNowAsync(Guid userId, string machine, string tabId, string? projectKey, string text, CancellationToken ct)
    {
        var delivery = await StoreAsync(userId, machine, tabId, projectKey, text, ct);
        if (delivery is null)
        {
            return null;
        }

        await PumpAsync(userId, machine, tabId, force: true);
        await using var scope = scopes.CreateAsyncScope();
        return await Db(scope).Set<TerminalDelivery>().AsNoTracking().FirstAsync(d => d.Id == delivery.Id && d.UserId == userId, ct);
    }

    /// <summary>The user's texts still waiting or needing them, oldest first.</summary>
    public async Task<IReadOnlyList<TerminalDelivery>> ListAsync(Guid userId, int limit, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await Db(scope).Set<TerminalDelivery>().AsNoTracking()
            .Where(d => d.UserId == userId && TerminalDeliveryStatus.Active.Contains(d.Status))
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Take(limit)
            .ToListAsync(ct);
    }

    /// <summary>
    /// The user cancels one of their own waiting texts. Never waits for a send in progress: the status change is
    /// conditional, so it loses cleanly to a send that claimed the text first (<see cref="TerminalCancelOutcome.BeingSent"/>).
    /// The user is told, and the tab's next text goes, in the background.
    /// </summary>
    public async Task<TerminalCancelOutcome> CancelAsync(Guid userId, Guid deliveryId, CancellationToken ct)
    {
        var cancelled = await ChangeUnlockedAsync(userId, deliveryId, [TerminalDeliveryStatus.Pending, TerminalDeliveryStatus.Attention],
            d => d.Status = TerminalDeliveryStatus.Cancelled, ct);
        if (cancelled is null)
        {
            await using var scope = scopes.CreateAsyncScope();
            var row = await Db(scope).Set<TerminalDelivery>().AsNoTracking().FirstOrDefaultAsync(d => d.Id == deliveryId && d.UserId == userId, ct);
            return row?.Status == TerminalDeliveryStatus.Sending ? TerminalCancelOutcome.BeingSent : TerminalCancelOutcome.NotWaiting;
        }

        Run(async () =>
        {
            await ShowAsync(cancelled, TerminalDeliveryNotice.Cancelled, CancellationToken.None);
            await PumpAsync(userId, cancelled.Machine, cancelled.TabId, force: true);
        });
        return MayHaveBeenTyped(cancelled) ? TerminalCancelOutcome.CancelledMayBeTyped : TerminalCancelOutcome.Cancelled;
    }

    /// <summary>
    /// The user asks to send again a text that needs them (typed but not submitted, or an unconfirmed timeout). It keeps
    /// its delivery id, so a terminal with delivery ids does not type it twice; the user's decision clears the doubt, so it
    /// may then also go to a tab that replaced the old one. False when it is not theirs or not waiting for them.
    /// </summary>
    public async Task<bool> ResendAsync(Guid userId, Guid deliveryId, CancellationToken ct)
    {
        var resent = await ChangeUnlockedAsync(userId, deliveryId, [TerminalDeliveryStatus.Attention], d =>
        {
            d.Status = TerminalDeliveryStatus.Pending;
            d.LastError = null;
            d.Uncertain = false;
            d.NextAttemptAt = time.GetUtcNow();
        }, ct);
        if (resent is not null)
        {
            Run(() => PumpAsync(userId, resent.Machine, resent.TabId, force: true));
        }

        return resent is not null;
    }

    /// <summary>The user's machines changed (connect, disconnect, tab list): tabs with waiting text that just became ready get it.</summary>
    public Task MachinesChangedAsync(Guid userId)
    {
        Run(() => ReactToMachinesAsync(userId));
        return Task.CompletedTask;
    }

    /// <summary>A turn ended in a tab: its waiting text goes now.</summary>
    public Task TurnFinishedAsync(Guid userId, string machine, string tabId)
    {
        Run(() => PumpAsync(userId, machine, tabId, force: true));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether <paramref name="deliveryId"/> names one of the user's texts from chat still kept by the outbox (waiting, or
    /// finished within <see cref="Retention"/>): a turn that text started is not shown back to the chat as typed at the computer.
    /// </summary>
    public async Task<bool> IsChatDeliveryAsync(Guid userId, string? deliveryId, CancellationToken ct)
    {
        if (!Guid.TryParse(deliveryId, out var id))
        {
            return false;
        }

        await using var scope = scopes.CreateAsyncScope();
        return await Db(scope).Set<TerminalDelivery>().AnyAsync(d => d.UserId == userId && d.Id == id, ct);
    }

    /// <summary>
    /// The terminal typed a text but skipped its Enter because a prompt opened. The delivery (by its id, else the one
    /// delivered to that tab within <see cref="DroppedWindow"/>) now needs the user: it blocks the tab's queue until they
    /// resend or cancel it. Nothing is typed again on its own. Taken under the tab's lock, so no next text is sent meanwhile.
    /// </summary>
    public async Task SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct)
    {
        TerminalDelivery? delivery = null;
        await WithTabLockAsync(userId, dropped.Machine, dropped.TabId, async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = Db(scope);
            var now = time.GetUtcNow();
            var mine = db.Set<TerminalDelivery>().AsTracking().Where(d => d.UserId == userId && d.Machine == dropped.Machine && d.TabId == dropped.TabId);
            var row = Guid.TryParse(dropped.DeliveryId, out var id)
                ? await mine.FirstOrDefaultAsync(d => d.Id == id, ct)
                : await mine.Where(d => d.Status == TerminalDeliveryStatus.Delivered && d.DeliveredAt >= now - DroppedWindow)
                    .OrderByDescending(d => d.DeliveredAt).FirstOrDefaultAsync(ct);
            if (row is not null && row.Status is TerminalDeliveryStatus.Delivered or TerminalDeliveryStatus.Sending)
            {
                row.Status = TerminalDeliveryStatus.Attention;
                row.LastError = TerminalDeliveryReason.Dropped;
                row.Uncertain = true;
                row.DeliveredAt = null;
                row.UpdatedAt = now;
                await db.SaveChangesAsync(ct);
                delivery = row;
            }
        });

        if (delivery is null)
        {
            await using var scope = scopes.CreateAsyncScope();
            if (NoticesIn(scope.ServiceProvider) is { } notices)
            {
                await notices.SendDroppedAsync(userId, dropped, ct);
            }

            return;
        }

        await ShowAsync(delivery, TerminalDeliveryNotice.NeedsAttention, ct);
    }

    /// <summary>
    /// Periodic work for every user: expires texts older than <see cref="Ttl"/> (telling the user), retries texts whose
    /// backoff is over or whose send lost its answer, and deletes finished texts after <see cref="Retention"/>.
    /// </summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        List<TerminalDelivery> expired;
        List<(Guid UserId, string Machine, string TabId)> due;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = Db(scope);
            var set = db.Set<TerminalDelivery>().AsNoTracking();
            expired = await set.Where(d => TerminalDeliveryStatus.Active.Contains(d.Status) && d.Status != TerminalDeliveryStatus.Sending && d.CreatedAt <= now - Ttl)
                .ToListAsync(ct);
            due = (await set.Where(d => (d.Status == TerminalDeliveryStatus.Pending && d.NextAttemptAt <= now)
                    || (d.Status == TerminalDeliveryStatus.Sending && d.UpdatedAt <= now - StaleSending))
                .Select(d => new { d.UserId, d.Machine, d.TabId }).Distinct().ToListAsync(ct))
                .Select(k => (k.UserId, k.Machine, k.TabId)).ToList();

            var finished = await db.Set<TerminalDelivery>().AsTracking()
                .Where(d => !TerminalDeliveryStatus.Active.Contains(d.Status) && d.UpdatedAt <= now - Retention)
                .ToListAsync(ct);
            if (finished.Count > 0)
            {
                db.Set<TerminalDelivery>().RemoveRange(finished);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // A row changed meanwhile (a late send_dropped): the next sweep looks again.
                }
            }
        }

        foreach (var row in expired)
        {
            if (await ChangeUnlockedAsync(row.UserId, row.Id, [TerminalDeliveryStatus.Pending, TerminalDeliveryStatus.Attention],
                    d => d.Status = TerminalDeliveryStatus.Expired, ct) is { } changed)
            {
                await ShowAsync(changed, TerminalDeliveryNotice.Expired, ct);
            }
        }

        foreach (var (userId, machine, tabId) in due.Concat(expired.Select(e => (e.UserId, e.Machine, e.TabId))).Distinct())
        {
            await PumpAsync(userId, machine, tabId, force: false);
        }
    }

    /// <summary>
    /// Completes once no background delivery is running, including those started meanwhile (for tests and shutdown). A
    /// text waiting for <see cref="SettleDelay"/> is not running.
    /// </summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_workGate)
            {
                running = [.. _work.Where(t => !t.IsCompleted)];
            }

            if (running.Length == 0)
            {
                return;
            }

            await Task.WhenAll(running);
        }
    }

    public static TimeSpan Backoff(int attempts)
    {
        var factor = Math.Pow(2, Math.Clamp(attempts - 1, 0, 16));
        return TimeSpan.FromTicks((long)Math.Min(FirstRetry.Ticks * factor, MaxRetry.Ticks));
    }

    /// <summary>
    /// Stores a text under the user's lock, so the limit check and the insert are one step. Its creation time is after
    /// every earlier text of the user as stored (at least a microsecond, the database's precision), so the order texts
    /// were sent in never depends on the clock's resolution or on this process's memory.
    /// </summary>
    private async Task<TerminalDelivery?> StoreAsync(Guid userId, string machine, string tabId, string? projectKey, string text, CancellationToken ct)
    {
        var gate = _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = Db(scope);
            var mine = db.Set<TerminalDelivery>().Where(d => d.UserId == userId);
            if (await mine.CountAsync(d => TerminalDeliveryStatus.Active.Contains(d.Status), ct) >= MaxActivePerUser)
            {
                return null;
            }

            var now = time.GetUtcNow();
            var latest = await mine.MaxAsync(d => (DateTimeOffset?)d.CreatedAt, ct);
            var created = latest is { } last && last >= now ? last.AddTicks(TimeSpan.TicksPerMicrosecond) : now;
            var delivery = new TerminalDelivery
            {
                Id = Guid.CreateVersion7(now),
                UserId = userId,
                Machine = machine,
                TabId = tabId,
                ProjectKey = projectKey,
                Text = text,
                Status = TerminalDeliveryStatus.Pending,
                NextAttemptAt = now,
                CreatedAt = created,
                UpdatedAt = now,
            };
            db.Set<TerminalDelivery>().Add(delivery);
            await db.SaveChangesAsync(ct);
            return delivery;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ReactToMachinesAsync(Guid userId)
    {
        List<(string Machine, string TabId)> tabs;
        await using (var scope = scopes.CreateAsyncScope())
        {
            tabs = (await Db(scope).Set<TerminalDelivery>().AsNoTracking()
                    .Where(d => d.UserId == userId && d.Status == TerminalDeliveryStatus.Pending)
                    .Select(d => new { d.Machine, d.TabId }).Distinct().ToListAsync(CancellationToken.None))
                .Select(t => (t.Machine, t.TabId)).ToList();
        }

        var machines = relay.GetMachines(userId);
        foreach (var key in _seen.Keys.Where(k => k.UserId == userId && !tabs.Contains((k.Machine, k.TabId))).ToList())
        {
            _seen.TryRemove(key, out _);
        }

        foreach (var (machine, tabId) in tabs)
        {
            var key = (userId, machine, tabId);
            var signal = Signal(machines, machine, tabId);
            var previous = _seen.GetValueOrDefault(key);
            _seen[key] = signal ?? string.Empty;
            if (signal is not null && signal != previous)
            {
                // A fresh tab list shows how the tab stands after the last text: no need to wait any longer.
                _settle.TryRemove(key, out _);
                await PumpAsync(userId, machine, tabId, force: true);
            }
        }
    }

    /// <summary>What makes the tab ready right now (machine, terminal, tab and its state), or null when it is not ready.</summary>
    private static string? Signal(IReadOnlyList<MachinePresence> machines, string machine, string tabId)
    {
        var presence = machines.FirstOrDefault(m => m.Name == machine);
        if (presence is not { Online: true, BridgeAvailable: true })
        {
            return null;
        }

        // A tab that is gone may come back under a new id (a restarted terminal): any change of the tab list is worth a look.
        var tab = presence.Tabs.FirstOrDefault(t => t.TabId == tabId);
        if (tab is null)
        {
            return "list:" + string.Join(',', presence.Tabs.Select(t => t.TabId + "=" + t.State));
        }

        return tab is { Remote: true, State: BridgeTabState.Idle or BridgeTabState.Working } ? $"tab:{tab.State}" : null;
    }

    private enum Attempt
    {
        Delivered,
        Waiting,

        /// <summary>The head is out of the queue without a delivery (failed, cancelled): the next text may go at once.</summary>
        Next,

        /// <summary>The tab was replaced by a new one of the same project; the queue moved there.</summary>
        Moved,
    }

    /// <summary>
    /// Sends the tab's texts in order until one has to wait. <paramref name="force"/> ignores the head's backoff (an event
    /// said the tab may be ready); the sweep does not force. After a delivery the next text waits <see cref="SettleDelay"/>.
    /// </summary>
    private Task PumpAsync(Guid userId, string machine, string tabId, bool force) =>
        WithTabLockAsync(userId, machine, tabId, async () =>
        {
            var key = (userId, machine, tabId);
            try
            {
                // Each round takes one text out of the queue or stops, so this bound is never reached in practice.
                for (var round = 0; round <= MaxActivePerUser; round++)
                {
                    List<TerminalDelivery> queue;
                    await using (var scope = scopes.CreateAsyncScope())
                    {
                        queue = await Db(scope).Set<TerminalDelivery>().AsNoTracking()
                            .Where(d => d.UserId == userId && d.Machine == machine && d.TabId == tabId && TerminalDeliveryStatus.Active.Contains(d.Status))
                            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
                            .ToListAsync(CancellationToken.None);
                    }

                    if (queue.Count == 0)
                    {
                        return;
                    }

                    var head = queue[0];
                    var now = time.GetUtcNow();
                    var stale = head.Status == TerminalDeliveryStatus.Sending && head.UpdatedAt <= now - StaleSending;
                    if (!stale && head.Status == TerminalDeliveryStatus.Pending && _settle.TryGetValue(key, out var until) && until > now)
                    {
                        PumpLater(key, until - now);
                        return;
                    }

                    var waits = head.Status == TerminalDeliveryStatus.Attention
                        || (head.Status == TerminalDeliveryStatus.Sending && !stale)
                        || (!force && !stale && head.NextAttemptAt > now);
                    var attempt = waits ? Attempt.Waiting : await AttemptAsync(head, stale);
                    switch (attempt)
                    {
                        case Attempt.Moved:
                            // The queue now belongs to the tab that replaced this one.
                            Run(() => PumpAsync(userId, machine, head.TabId, force: true));
                            return;
                        case Attempt.Waiting:
                            await ShowBehindAsync(queue.Skip(1));
                            return;
                        case Attempt.Delivered:
                            _settle[key] = time.GetUtcNow() + SettleDelay;
                            break;
                    }

                    force = true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The rows stay as they are; the sweep tries again.
                logger.LogWarning(ex, "Delivering terminal text of user {UserId} failed.", userId);
            }
        });

    /// <summary>Pumps the tab again after <paramref name="delay"/> (one timer per tab).</summary>
    private void PumpLater((Guid UserId, string Machine, string TabId) key, TimeSpan delay)
    {
        ITimer? timer = null;
        timer = time.CreateTimer(_ =>
        {
            if (_timers.TryRemove(new KeyValuePair<(Guid, string, string), ITimer>(key, timer!)))
            {
                timer!.Dispose();
            }

            Run(() => PumpAsync(key.UserId, key.Machine, key.TabId, force: true));
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (_timers.TryGetValue(key, out _) || !_timers.TryAdd(key, timer))
        {
            // One is already set for this tab.
            timer.Dispose();
            return;
        }

        timer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>One attempt for the head of a tab's queue.</summary>
    private async Task<Attempt> AttemptAsync(TerminalDelivery head, bool lostAnswer)
    {
        var machines = relay.GetMachines(head.UserId);
        // An attempt in this state is enough: the same tab list does not trigger another one.
        _seen[(head.UserId, head.Machine, head.TabId)] = Signal(machines, head.Machine, head.TabId) ?? string.Empty;
        var presence = machines.FirstOrDefault(m => m.Name == head.Machine);
        var tab = presence?.Tabs.FirstOrDefault(t => t.TabId == head.TabId);
        if (lostAnswer)
        {
            // The server restarted (or the answer was lost) while it was being sent: it may or may not have been typed.
            return await AmbiguousAsync(head, tab, TerminalDeliveryReason.Timeout);
        }

        var hold = presence switch
        {
            not { Online: true } => TerminalDeliveryReason.Offline,
            not { BridgeAvailable: true } => TerminalDeliveryReason.NoTerminal,
            _ => null,
        };
        if (hold is null && tab is null && Retarget(head, presence!) is { } moved)
        {
            if (MayHaveBeenTyped(head))
            {
                // The new tab's terminal does not know this delivery id: sending it there could type it twice.
                await FinishAsync(head, TerminalDeliveryStatus.Attention,
                    head.LastError == TerminalDeliveryReason.Dropped ? TerminalDeliveryReason.Dropped : TerminalDeliveryReason.Timeout, TerminalDeliveryNotice.NeedsAttention);
                return Attempt.Waiting;
            }

            await MoveQueueAsync(head, moved.TabId);
            return Attempt.Moved;
        }

        hold ??= tab switch
        {
            null => TerminalDeliveryReason.TabGone,
            { Remote: false } => TerminalDeliveryReason.RemoteDisabled,
            { State: BridgeTabState.None } => TerminalDeliveryReason.NoClaude,
            { State: BridgeTabState.Waiting } => TerminalDeliveryReason.Busy,
            _ => null,
        };
        if (hold is not null)
        {
            await HoldAsync(head, hold);
            return Attempt.Waiting;
        }

        if (await ChangeUnlockedAsync(head.UserId, head.Id, [TerminalDeliveryStatus.Pending], d =>
            {
                d.Status = TerminalDeliveryStatus.Sending;
                d.Attempts++;
            }, CancellationToken.None) is not { } sending)
        {
            // Cancelled meanwhile (or claimed elsewhere): look at the queue again.
            return Attempt.Next;
        }

        var result = await relay.RequestAsync(head.UserId, head.Machine, BridgeCommand.SendText(tab!.TabId, head.Text, head.Id.ToString()), SendTimeout, CancellationToken.None);
        switch (result)
        {
            case { Outcome: BridgeCommandOutcome.Sent, Ok: true }:
                // Only a recorded delivery lets the next text go (never loop on a row that did not change).
                return await DeliveredAsync(sending) ? Attempt.Delivered : Attempt.Waiting;
            case { Outcome: BridgeCommandOutcome.MachineOffline }:
                await HoldAsync(sending, TerminalDeliveryReason.Offline);
                return Attempt.Waiting;
            case { Outcome: BridgeCommandOutcome.NoBridge }:
                await HoldAsync(sending, TerminalDeliveryReason.NoTerminal);
                return Attempt.Waiting;
            case { Outcome: BridgeCommandOutcome.WorkDisabled }:
                await HoldAsync(sending, TerminalDeliveryReason.WorkOff);
                return Attempt.Waiting;
            case { Outcome: BridgeCommandOutcome.Invalid }:
                await FinishAsync(sending, TerminalDeliveryStatus.Failed, TerminalDeliveryReason.Invalid, TerminalDeliveryNotice.Failed);
                return Attempt.Next;
        }

        switch (result.Error)
        {
            case "timeout" or "bridge_unavailable":
                return await AmbiguousAsync(sending, tab, result.Error);
            case "invalid":
                await FinishAsync(sending, TerminalDeliveryStatus.Failed, TerminalDeliveryReason.Invalid, TerminalDeliveryNotice.Failed);
                return Attempt.Next;
            default:
                await HoldAsync(sending, result.Error switch
                {
                    "busy" => TerminalDeliveryReason.Busy,
                    "unknown_tab" => TerminalDeliveryReason.TabGone,
                    "remote_disabled" => TerminalDeliveryReason.RemoteDisabled,
                    "no_claude" => TerminalDeliveryReason.NoClaude,
                    _ => TerminalDeliveryReason.Error,
                });
                return Attempt.Waiting;
        }
    }

    /// <summary>
    /// No answer, so the text may have been typed. A terminal with delivery ids types an id once: retrying with the same id
    /// on the same tab is safe. With any other terminal a retry could type it twice, so the user decides.
    /// </summary>
    private async Task<Attempt> AmbiguousAsync(TerminalDelivery delivery, BridgeTab? tab, string reason)
    {
        if (tab is { DeliveryIds: true })
        {
            await HoldAsync(delivery, reason, uncertain: true);
        }
        else
        {
            await FinishAsync(delivery, TerminalDeliveryStatus.Attention, reason, TerminalDeliveryNotice.NeedsAttention, uncertain: true);
        }

        return Attempt.Waiting;
    }

    /// <summary>The only tab of the same project with Claude on that machine, when the delivery's tab is gone; else null.</summary>
    private static BridgeTab? Retarget(TerminalDelivery delivery, MachinePresence machine)
    {
        if (delivery.ProjectKey is not { } key)
        {
            return null;
        }

        var candidates = machine.Tabs.Where(t => t.State != BridgeTabState.None && WorkspaceProjects.KeyOf(machine.Name, t) == key).Take(2).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>
    /// Moves the old tab's waiting texts to its replacement, keeping their order. Only the head was ever sent, and the caller
    /// checked it cannot have been typed; any other text that could have been (never expected) goes to the user instead.
    /// </summary>
    private async Task MoveQueueAsync(TerminalDelivery head, string tabId)
    {
        List<TerminalDelivery> doubtful;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = Db(scope);
            var rows = await db.Set<TerminalDelivery>().AsTracking()
                .Where(d => d.UserId == head.UserId && d.Machine == head.Machine && d.TabId == head.TabId && TerminalDeliveryStatus.Active.Contains(d.Status))
                .ToListAsync(CancellationToken.None);
            doubtful = [.. rows.Where(MayHaveBeenTyped)];
            foreach (var row in rows.Except(doubtful))
            {
                row.TabId = tabId;
                row.UpdatedAt = time.GetUtcNow();
            }

            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("Moved {Count} waiting terminal text(s) of user {UserId} to a new tab of the same project.", rows.Count - doubtful.Count, head.UserId);
        }

        foreach (var row in doubtful.Where(d => d.Status != TerminalDeliveryStatus.Attention))
        {
            await FinishAsync(row, TerminalDeliveryStatus.Attention, TerminalDeliveryReason.Timeout, TerminalDeliveryNotice.NeedsAttention);
        }

        head.TabId = tabId;
    }

    /// <param name="uncertain">The attempt may have typed it: marked so for good (only the user's resend clears it).</param>
    private async Task HoldAsync(TerminalDelivery delivery, string reason, bool uncertain = false)
    {
        var previous = delivery.LastError;
        var hadNotice = delivery.NoticeRef is not null;
        var held = await ChangeUnlockedAsync(delivery.UserId, delivery.Id, [TerminalDeliveryStatus.Pending, TerminalDeliveryStatus.Sending], d =>
        {
            d.Status = TerminalDeliveryStatus.Pending;
            d.LastError = reason;
            d.Uncertain |= uncertain;
            d.NextAttemptAt = time.GetUtcNow() + Backoff(Math.Max(d.Attempts, 1));
        }, CancellationToken.None);
        if (held is not null && (!hadNotice || previous != reason))
        {
            await ShowAsync(held, TerminalDeliveryNotice.Queued, CancellationToken.None);
        }
    }

    private async Task<bool> DeliveredAsync(TerminalDelivery delivery)
    {
        var done = await ChangeUnlockedAsync(delivery.UserId, delivery.Id, [TerminalDeliveryStatus.Sending], d =>
        {
            d.Status = TerminalDeliveryStatus.Delivered;
            d.LastError = null;
            d.DeliveredAt = time.GetUtcNow();
        }, CancellationToken.None);
        if (done is { NoticeRef: not null })
        {
            await ShowAsync(done, TerminalDeliveryNotice.Delivered, CancellationToken.None);
        }

        return done is not null;
    }

    private async Task FinishAsync(TerminalDelivery delivery, string status, string reason, TerminalDeliveryNotice notice, bool uncertain = false)
    {
        if (await ChangeUnlockedAsync(delivery.UserId, delivery.Id, [TerminalDeliveryStatus.Sending, TerminalDeliveryStatus.Pending], d =>
            {
                d.Status = status;
                d.LastError = reason;
                d.Uncertain |= uncertain;
            }, CancellationToken.None) is { } changed)
        {
            await ShowAsync(changed, notice, CancellationToken.None);
        }
    }

    /// <summary>Texts behind a waiting one are told so once, when they have no message yet.</summary>
    private async Task ShowBehindAsync(IEnumerable<TerminalDelivery> waiting)
    {
        foreach (var delivery in waiting.Where(d => d.NoticeRef is null && d.Status == TerminalDeliveryStatus.Pending))
        {
            if (await ChangeUnlockedAsync(delivery.UserId, delivery.Id, [TerminalDeliveryStatus.Pending], d => d.LastError = TerminalDeliveryReason.Behind,
                    CancellationToken.None) is { } behind)
            {
                await ShowAsync(behind, TerminalDeliveryNotice.Queued, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Applies <paramref name="change"/> when the row is the user's and in one of <paramref name="from"/>; returns it as saved,
    /// or null. The save is conditional on the status read, so of two racing changes only the first wins.
    /// </summary>
    private async Task<TerminalDelivery?> ChangeUnlockedAsync(Guid userId, Guid deliveryId, IReadOnlyList<string> from, Action<TerminalDelivery> change, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = Db(scope);
        var row = await db.Set<TerminalDelivery>().AsTracking().FirstOrDefaultAsync(d => d.Id == deliveryId && d.UserId == userId, ct);
        if (row is null || !from.Contains(row.Status))
        {
            return null;
        }

        change(row);
        row.UpdatedAt = time.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone else changed its status first (a cancel racing a send): theirs stands.
            return null;
        }

        return row;
    }

    private async Task ShowAsync(TerminalDelivery delivery, TerminalDeliveryNotice notice, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (NoticesIn(scope.ServiceProvider) is not { } notices)
            {
                return;
            }

            var reference = await notices.ShowAsync(delivery, notice, ct);
            if (reference is not null && reference != delivery.NoticeRef)
            {
                var db = Db(scope);
                var row = await db.Set<TerminalDelivery>().AsTracking().FirstOrDefaultAsync(d => d.Id == delivery.Id && d.UserId == delivery.UserId, ct);
                if (row is not null)
                {
                    row.NoticeRef = reference;
                    await db.SaveChangesAsync(ct);
                }

                delivery.NoticeRef = reference;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Telling the user is best effort; the delivery itself goes on.
            logger.LogWarning(ex, "Telling user {UserId} about a terminal delivery failed.", delivery.UserId);
        }
    }

    private ITerminalDeliveryNotices? NoticesIn(IServiceProvider? services) => Notices ?? services?.GetService<ITerminalDeliveryNotices>();

    private async Task WithTabLockAsync(Guid userId, string machine, string tabId, Func<Task> work)
    {
        var gate = _locks.GetOrAdd((userId, machine, tabId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            await work();
        }
        finally
        {
            gate.Release();
        }
    }

    private void Run(Func<Task> work)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A terminal delivery task failed.");
            }
        });
        lock (_workGate)
        {
            _work.RemoveAll(t => t.IsCompleted);
            _work.Add(task);
        }
    }

    private static IMaiordomusDb Db(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<IMaiordomusDb>();
}
