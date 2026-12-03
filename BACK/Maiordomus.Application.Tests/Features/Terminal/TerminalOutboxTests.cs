using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Tests.Features.Telegram;
using Maiordomus.Application.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Terminal;

/// <summary>
/// The delivery outbox over the in-memory database and a fake relay: chat text for a tab is stored first and reaches
/// the tab eventually, in order, at most once, with the user told why it waits.
/// </summary>
public class TerminalOutboxTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly FakeAgentRelay _relay = new();
    private readonly RecordingNotices _notices = new();
    private readonly TerminalOutbox _outbox;

    public TerminalOutboxTests()
    {
        _outbox = new TerminalOutbox(_relay, Scopes(_db, _time), _time, NullLogger<TerminalOutbox>.Instance) { Notices = _notices };
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MachinePresence Desk(
        BridgeTabState state = BridgeTabState.Idle, bool online = true, bool dedup = false, string tabId = "12-1", string project = "github.com/owner/api") =>
        new("desk", online, TestClock.DefaultStart, "0.4.0", online, online ? [new BridgeTab(tabId, "api", state, true, true, null, "/work/api", project, dedup)] : []);

    private List<BridgeCommand> Sends => [.. _relay.Requests.Where(r => r.Command.Kind == BridgeCommandKind.SendText).Select(r => r.Command)];

    private async Task<TerminalDelivery> EnqueueAsync(string text, Guid? user = null)
    {
        var delivery = await _outbox.EnqueueAsync(user ?? Ana, "desk", "12-1", "github.com/owner/api", text, Ct);
        await _outbox.WhenIdleAsync();
        return delivery!;
    }

    private async Task<TerminalDelivery> RowAsync(Guid id) => (await _db.AllAsync<TerminalDelivery>()).Single(d => d.Id == id);

    private async Task SettleAsync(Func<Task> action)
    {
        await action();
        await _outbox.WhenIdleAsync();
    }

    [Fact]
    public async Task Text_for_a_ready_tab_is_typed_at_once_with_its_delivery_id_and_nothing_is_posted()
    {
        _relay.Machines[Ana] = [Desk()];

        var delivery = await EnqueueAsync("run tests");

        var sent = Assert.Single(Sends);
        Assert.Equal(("12-1", "run tests", delivery.Id.ToString()), (sent.TabId, sent.Text, sent.DeliveryId));
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await RowAsync(delivery.Id)).Status);
        Assert.Empty(_notices.Shown);
    }

    [Fact]
    public async Task An_offline_pc_keeps_the_text_says_so_and_delivers_it_on_reconnect_with_a_confirmation()
    {
        _relay.Machines[Ana] = [Desk(online: false)];

        var delivery = await EnqueueAsync("run tests");

        Assert.Empty(Sends);
        var queued = Assert.Single(_notices.Shown);
        Assert.Equal((TerminalDeliveryNotice.Queued, TerminalDeliveryReason.Offline), (queued.Notice, queued.Reason));

        _relay.Machines[Ana] = [Desk()];
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Equal(delivery.Id.ToString(), Assert.Single(Sends).DeliveryId);
        var row = await RowAsync(delivery.Id);
        Assert.Equal(TerminalDeliveryStatus.Delivered, row.Status);
        var delivered = _notices.Shown[^1];
        Assert.Equal(TerminalDeliveryNotice.Delivered, delivered.Notice);
        Assert.Equal(queued.Ref, delivered.PreviousRef);
    }

    [Fact]
    public async Task A_closed_terminal_or_a_gone_tab_keep_the_text_with_their_own_reason()
    {
        _relay.Machines[Ana] = [new MachinePresence("desk", true, TestClock.DefaultStart, "0.4.0", false, [])];
        await EnqueueAsync("one");
        Assert.Equal(TerminalDeliveryReason.NoTerminal, _notices.Shown[^1].Reason);

        _relay.Machines[Ana] = [Desk(tabId: "12-9", project: "github.com/owner/other")];
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Equal(TerminalDeliveryReason.TabGone, _notices.Shown[^1].Reason);
        Assert.Empty(Sends);
    }

    [Fact]
    public async Task A_new_tab_of_the_same_project_gets_the_text_of_a_tab_that_is_gone()
    {
        _relay.Machines[Ana] = [Desk(online: false)];
        var delivery = await EnqueueAsync("run tests");

        _relay.Machines[Ana] = [Desk(tabId: "30-1")];
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Equal("30-1", Assert.Single(Sends).TabId);
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await RowAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task A_waiting_tab_is_not_typed_into_and_the_text_goes_once_it_turns_idle()
    {
        _relay.Machines[Ana] = [Desk(BridgeTabState.Waiting)];

        var delivery = await EnqueueAsync("run tests");

        Assert.Empty(Sends);
        Assert.Equal((TerminalDeliveryNotice.Queued, TerminalDeliveryReason.Busy), (_notices.Shown[^1].Notice, _notices.Shown[^1].Reason));

        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));
        Assert.Empty(Sends);

        _relay.Machines[Ana] = [Desk(BridgeTabState.Idle)];
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Single(Sends);
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await RowAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task A_busy_answer_waits_for_the_next_state_change_or_a_finished_turn()
    {
        _relay.Machines[Ana] = [Desk(BridgeTabState.Idle)];
        _relay.Results[BridgeCommandKind.SendText] = BridgeCommandResult.Failed("busy");

        var delivery = await EnqueueAsync("run tests");
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Single(Sends);
        Assert.Equal(TerminalDeliveryReason.Busy, (await RowAsync(delivery.Id)).LastError);

        _relay.Results.Remove(BridgeCommandKind.SendText);
        await SettleAsync(() => _outbox.TurnFinishedAsync(Ana, "desk", "12-1"));

        Assert.Equal(2, Sends.Count);
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await RowAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task Texts_for_one_tab_go_in_order_and_a_later_one_waits_behind_an_earlier_one()
    {
        _relay.Machines[Ana] = [Desk(online: false)];

        var first = await _outbox.EnqueueAsync(Ana, "desk", "12-1", null, "first", Ct);
        var second = await _outbox.EnqueueAsync(Ana, "desk", "12-1", null, "second", Ct);
        var third = await _outbox.EnqueueAsync(Ana, "desk", "12-1", null, "third", Ct);
        await _outbox.WhenIdleAsync();

        Assert.Contains(_notices.Shown, n => n.Id == second!.Id && n.Reason == TerminalDeliveryReason.Behind);

        _relay.Machines[Ana] = [Desk()];
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Equal(["first", "second", "third"], Sends.Select(s => s.Text));
        Assert.All(await _db.AllAsync<TerminalDelivery>(), d => Assert.Equal(TerminalDeliveryStatus.Delivered, d.Status));
        Assert.NotNull(first);
        Assert.NotNull(third);
    }

    [Fact]
    public async Task A_timeout_on_a_terminal_with_delivery_ids_is_retried_with_the_same_id_after_the_backoff()
    {
        _relay.Machines[Ana] = [Desk(dedup: true)];
        _relay.Results[BridgeCommandKind.SendText] = BridgeCommandResult.Failed("timeout");

        var delivery = await EnqueueAsync("run tests");

        Assert.Equal(TerminalDeliveryStatus.Pending, (await RowAsync(delivery.Id)).Status);
        await _outbox.SweepAsync(Ct);
        Assert.Single(Sends);

        _relay.Results.Remove(BridgeCommandKind.SendText);
        _time.Advance(TerminalOutbox.FirstRetry);
        await _outbox.SweepAsync(Ct);

        Assert.Equal([delivery.Id.ToString(), delivery.Id.ToString()], Sends.Select(s => s.DeliveryId));
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await RowAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task A_timeout_on_a_terminal_without_delivery_ids_is_never_retried_on_its_own_the_user_decides()
    {
        _relay.Machines[Ana] = [Desk(dedup: false)];
        _relay.Results[BridgeCommandKind.SendText] = BridgeCommandResult.Failed("timeout");

        var delivery = await EnqueueAsync("run tests");
        _relay.Results.Remove(BridgeCommandKind.SendText);
        _time.Advance(TimeSpan.FromHours(1));
        await _outbox.SweepAsync(Ct);
        await SettleAsync(() => _outbox.MachinesChangedAsync(Ana));

        Assert.Single(Sends);
        Assert.Equal(TerminalDeliveryStatus.Attention, (await RowAsync(delivery.Id)).Status);
        Assert.Equal(TerminalDeliveryNotice.NeedsAttention, _notices.Shown[^1].Notice);

        Assert.True(await _outbox.ResendAsync(Ana, delivery.Id, Ct));
        await _outbox.WhenIdleAsync();

        Assert.Equal([delivery.Id.ToString(), delivery.Id.ToString()], Sends.Select(s => s.DeliveryId));
        Assert.Equal(TerminalDeliveryStatus.Delivered, (await RowAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task A_send_lost_in_a_restart_is_treated_as_a_timeout()
    {
        _relay.Machines[Ana] = [Desk()];
        var id = Guid.NewGuid();
        await _db.AddAsync(new TerminalDelivery
        {
            Id = id, UserId = Ana, Machine = "desk", TabId = "12-1", Text = "lost", Status = TerminalDeliveryStatus.Sending, Attempts = 1,
            NextAttemptAt = _time.GetUtcNow(), CreatedAt = _time.GetUtcNow(), UpdatedAt = _time.GetUtcNow(),
        });

        await _outbox.SweepAsync(Ct);
        Assert.Equal(TerminalDeliveryStatus.Sending, (await RowAsync(id)).Status);

        _time.Advance(TerminalOutbox.StaleSending);
        await _outbox.SweepAsync(Ct);

        Assert.Empty(Sends);
        Assert.Equal(TerminalDeliveryStatus.Attention, (await RowAsync(id)).Status);
    }

    [Fact]
    public async Task Send_dropped_marks_the_delivery_as_needing_the_user_and_blocks_the_queue_until_resent()
    {
        _relay.Machines[Ana] = [Desk()];
        var delivery = await EnqueueAsync("first");

        await _outbox.SendDroppedAsync(Ana, new BridgeSendDropped("desk", "12-1", "api", delivery.Id.ToString()), Ct);
        var next = await EnqueueAsync("second");

        var row = await RowAsync(delivery.Id);
        Assert.Equal((TerminalDeliveryStatus.Attention, TerminalDeliveryReason.Dropped), (row.Status, row.LastError));
        Assert.Contains(_notices.Shown, n => n.Id == delivery.Id && n.Notice == TerminalDeliveryNotice.NeedsAttention);
        Assert.Single(Sends);
        Assert.Equal(TerminalDeliveryStatus.Pending, (await RowAsync(next.Id)).Status);

        Assert.True(await _outbox.ResendAsync(Ana, delivery.Id, Ct));
        await _outbox.WhenIdleAsync();

        Assert.Equal(["first", "first", "second"], Sends.Select(s => s.Text));
    }

    [Fact]
    public async Task Send_dropped_without_an_id_goes_to_the_text_just_delivered_to_that_tab_or_is_reported_as_is()
    {
        _relay.Machines[Ana] = [Desk()];
        var delivery = await EnqueueAsync("first");

        await _outbox.SendDroppedAsync(Ana, new BridgeSendDropped("desk", "12-1", "api"), Ct);
        Assert.Equal(TerminalDeliveryStatus.Attention, (await RowAsync(delivery.Id)).Status);

        await _outbox.SendDroppedAsync(Ana, new BridgeSendDropped("desk", "12-1", "api"), Ct);
        Assert.Single(_notices.Dropped);
    }

    [Fact]
    public async Task Text_not_delivered_within_a_day_expires_and_the_user_is_told()
    {
        _relay.Machines[Ana] = [Desk(online: false)];
        var delivery = await EnqueueAsync("run tests");

        _time.Advance(TerminalOutbox.Ttl - TimeSpan.FromMinutes(1));
        await _outbox.SweepAsync(Ct);
        Assert.Equal(TerminalDeliveryStatus.Pending, (await RowAsync(delivery.Id)).Status);

        _time.Advance(TimeSpan.FromMinutes(1));
        await _outbox.SweepAsync(Ct);

        Assert.Equal(TerminalDeliveryStatus.Expired, (await RowAsync(delivery.Id)).Status);
        Assert.Equal(TerminalDeliveryNotice.Expired, _notices.Shown[^1].Notice);
    }

    [Fact]
    public async Task The_user_can_list_and_cancel_waiting_text_and_the_next_one_then_goes()
    {
        _relay.Machines[Ana] = [Desk(BridgeTabState.Waiting)];
        var first = await EnqueueAsync("first");
        var second = await EnqueueAsync("second");

        Assert.Equal([first.Id, second.Id], (await _outbox.ListAsync(Ana, 10, Ct)).Select(d => d.Id));

        Assert.True(await _outbox.CancelAsync(Ana, first.Id, Ct));
        await _outbox.WhenIdleAsync();

        Assert.Equal(TerminalDeliveryStatus.Cancelled, (await RowAsync(first.Id)).Status);
        Assert.Equal(TerminalDeliveryNotice.Cancelled, _notices.Shown.Last(n => n.Id == first.Id).Notice);
        Assert.False(await _outbox.CancelAsync(Ana, first.Id, Ct));
        Assert.Equal([second.Id], (await _outbox.ListAsync(Ana, 10, Ct)).Select(d => d.Id));
    }

    [Fact]
    public async Task Another_users_machines_buttons_and_events_never_touch_your_texts()
    {
        _relay.Machines[Ana] = [Desk(online: false)];
        _relay.Machines[Bob] = [Desk()];
        var delivery = await EnqueueAsync("ana's text");

        await SettleAsync(() => _outbox.MachinesChangedAsync(Bob));
        await SettleAsync(() => _outbox.TurnFinishedAsync(Bob, "desk", "12-1"));
        await _outbox.SendDroppedAsync(Bob, new BridgeSendDropped("desk", "12-1", "api", delivery.Id.ToString()), Ct);

        Assert.Empty(Sends);
        Assert.False(await _outbox.CancelAsync(Bob, delivery.Id, Ct));
        Assert.Empty(await _outbox.ListAsync(Bob, 10, Ct));
        Assert.Equal(TerminalDeliveryStatus.Pending, (await RowAsync(delivery.Id)).Status);
    }

    [Fact]
    public async Task A_user_with_too_many_waiting_texts_is_refused()
    {
        _relay.Machines[Ana] = [Desk(online: false)];
        for (var i = 0; i < TerminalOutbox.MaxActivePerUser; i++)
        {
            Assert.NotNull(await _outbox.EnqueueAsync(Ana, "desk", "12-1", null, $"text {i}", Ct));
        }

        Assert.Null(await _outbox.EnqueueAsync(Ana, "desk", "12-1", null, "one too many", Ct));
        await _outbox.WhenIdleAsync();
    }

    [Fact]
    public void Backoff_doubles_up_to_ten_minutes()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), TerminalOutbox.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(60), TerminalOutbox.Backoff(2));
        Assert.Equal(TimeSpan.FromMinutes(10), TerminalOutbox.Backoff(20));
    }

    public sealed class RecordingNotices : ITerminalDeliveryNotices
    {
        private int _next;

        public List<(Guid Id, TerminalDeliveryNotice Notice, string? Reason, string? PreviousRef, string Ref)> Shown { get; } = [];
        public List<BridgeSendDropped> Dropped { get; } = [];

        public Task<string?> ShowAsync(TerminalDelivery delivery, TerminalDeliveryNotice notice, CancellationToken ct)
        {
            lock (Shown)
            {
                var reference = delivery.NoticeRef ?? $"ref-{++_next}";
                Shown.Add((delivery.Id, notice, delivery.LastError, delivery.NoticeRef, reference));
                return Task.FromResult<string?>(reference);
            }
        }

        public Task SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct)
        {
            Dropped.Add(dropped);
            return Task.CompletedTask;
        }
    }
}
