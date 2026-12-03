using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>What the chat shows while text waits in the delivery outbox: why, the prompt's buttons, and the outcome.</summary>
public class TelegramDeliveryTests
{
    private const long AnaChat = 100;
    private const long BobChat = 200;
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly BridgeNeedsYou Prompt = new("desk", "12-3", "infra", "Permission: Bash(npm test)", [new BridgeOption("1", "Yes"), new BridgeOption("2", "No")]);

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramBackgroundWork _background = new();
    private readonly TelegramWorkspace _workspace;

    public TelegramDeliveryTests()
    {
        _workspace = TelegramUpdateHandlerTests.Workspace(_db, _clock, _telegram, _relay, _background);
        _relay.Machines[Ana] = [TelegramDashboardTests.Desk];
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SetUpAsync(string tab = "12-3")
    {
        await _db.AddAsync(
            new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart },
            new TelegramLink { UserId = Bob, ChatId = BobChat, LinkedAt = TestClock.DefaultStart });
        await new SaveSelectionHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveSelectionRequest(Ana, WorkspaceMode.Work, "desk", tab));
    }

    private static MachinePresence DeskWith(BridgeTabState infra) =>
        TelegramDashboardTests.Desk with { Tabs = [.. TelegramDashboardTests.Desk.Tabs.Select(t => t.TabId == "12-3" ? t with { State = infra } : t)] };

    private async Task SendAsync(string text)
    {
        Assert.Null(await _workspace.SendTextAsync(Ana, text, Ct));
        await _workspace.Outbox.WhenIdleAsync();
    }

    private async Task TabsChangedAsync(Guid user)
    {
        await _workspace.MachinesChangedAsync(user, Ct);
        await _workspace.Outbox.WhenIdleAsync();
    }

    private IEnumerable<string> Typed => _relay.Commands.Where(c => c.Command.Kind == BridgeCommandKind.SendText).Select(c => c.Command.Text!);

    [Fact]
    public async Task Text_for_a_tab_with_an_open_prompt_shows_the_prompt_and_its_buttons_and_is_queued()
    {
        await SetUpAsync();
        await _workspace.NeedsYouAsync(Ana, Prompt, Ct);
        var before = _telegram.WithKeyboard.Count;

        await SendAsync("deploy");

        Assert.Empty(Typed);
        var notice = Assert.Single(_telegram.WithKeyboard.Skip(before));
        Assert.Equal("❗ infra on desk needs you: Permission: Bash(npm test)\n📥 Queued — I'll send it when the prompt closes.\n“deploy”", notice.Text);
        var buttons = notice.Keyboard.Rows.SelectMany(r => r).ToList();
        Assert.Contains(buttons, b => b.Data == TelegramCallbacks.Answer("desk", "12-3", "1") && b.Text == "Yes");
        Assert.Contains(buttons, b => b.Data == TelegramCallbacks.Answer("desk", "12-3", "2"));
        Assert.Contains(buttons, b => b.Data == TelegramCallbacks.Answer("desk", "12-3", BridgeRules.EscapeChoice));
        var delivery = Assert.Single(await _db.AllAsync<TerminalDelivery>());
        Assert.Contains(buttons, b => b.Data == TelegramCallbacks.CancelDelivery(delivery.Id));
    }

    [Fact]
    public async Task Queued_text_is_typed_once_when_the_tab_turns_idle_and_the_notice_says_it_was_delivered()
    {
        await SetUpAsync();
        await SendAsync("deploy");
        var notice = _telegram.WithKeyboard[^1];

        _relay.Machines[Ana] = [DeskWith(BridgeTabState.Idle)];
        await TabsChangedAsync(Ana);
        await TabsChangedAsync(Ana);

        Assert.Equal(["deploy"], Typed);
        var edit = _telegram.Edits[^1];
        Assert.Equal((AnaChat, notice.MessageId), (edit.ChatId, edit.MessageId));
        Assert.Equal("✅ Delivered to infra on desk: “deploy”", edit.Text);
        Assert.Empty(edit.Keyboard.Rows);
    }

    [Fact]
    public async Task Another_users_tab_updates_never_send_your_queued_text()
    {
        await SetUpAsync();
        await SendAsync("ana's text");
        _relay.Machines[Bob] = [DeskWith(BridgeTabState.Idle)];

        await TabsChangedAsync(Bob);

        Assert.Empty(Typed);
        Assert.Equal(TerminalDeliveryStatus.Pending, Assert.Single(await _db.AllAsync<TerminalDelivery>()).Status);
        Assert.DoesNotContain(_telegram.Sent, m => m.ChatId == BobChat);
    }

    [Fact]
    public async Task Send_dropped_shows_the_prompt_buttons_and_a_resend_button()
    {
        await SetUpAsync(tab: "12-2");
        await SendAsync("run tests");
        var delivery = Assert.Single(await _db.AllAsync<TerminalDelivery>());
        await _workspace.NeedsYouAsync(Ana, Prompt with { TabId = "12-2", Title = "web" }, Ct);
        _relay.Machines[Ana] = [TelegramDashboardTests.Desk with
        {
            Tabs = [.. TelegramDashboardTests.Desk.Tabs.Select(t => t.TabId == "12-2" ? t with { State = BridgeTabState.Waiting } : t)],
        }];

        await _workspace.SendDroppedAsync(Ana, new BridgeSendDropped("desk", "12-2", "web", delivery.Id.ToString()), Ct);
        await _background.WhenIdleAsync();
        await _workspace.Outbox.WhenIdleAsync();

        var notice = _telegram.WithKeyboard[^1];
        Assert.StartsWith("⚠️ Typed into web on desk but not sent: a prompt opened before Enter.\nPrompt: Permission: Bash(npm test)", notice.Text);
        var buttons = notice.Keyboard.Rows.SelectMany(r => r).Select(b => b.Data).ToList();
        Assert.Contains(TelegramCallbacks.Answer("desk", "12-2", "1"), buttons);
        Assert.Contains(TelegramCallbacks.ResendDelivery(delivery.Id), buttons);
        Assert.Equal(TerminalDeliveryStatus.Attention, Assert.Single(await _db.AllAsync<TerminalDelivery>()).Status);
    }

    [Fact]
    public async Task Queue_lists_waiting_texts_and_its_buttons_cancel_only_your_own()
    {
        await SetUpAsync();
        await SendAsync("first");
        var delivery = Assert.Single(await _db.AllAsync<TerminalDelivery>());

        var (text, keyboard) = await _workspace.QueueAsync(Ana, Ct);

        Assert.Equal("📥 Waiting for your terminals:\n1. infra on desk — a prompt is open: “first”", text);
        Assert.Equal(TelegramCallbacks.CancelDelivery(delivery.Id), Assert.Single(keyboard!.Rows.SelectMany(r => r)).Data);
        Assert.Equal(TelegramBotTexts.DeliveryNotWaiting, await _workspace.CancelDeliveryAsync(Bob, delivery.Id, Ct));
        Assert.Equal("Cancelled: it will not be sent.", await _workspace.CancelDeliveryAsync(Ana, delivery.Id, Ct));
        await _workspace.Outbox.WhenIdleAsync();
        Assert.Equal("Nothing is waiting to be typed into your terminals.", (await _workspace.QueueAsync(Ana, Ct)).Text);
    }

    [Fact]
    public void Delivery_buttons_round_trip_and_forged_ones_parse_to_nothing()
    {
        var id = Guid.NewGuid();

        Assert.Equal(new TelegramCallbackData(TelegramCallbackAction.CancelDelivery, DeliveryId: id), TelegramCallbacks.Parse(TelegramCallbacks.CancelDelivery(id)));
        Assert.Equal(new TelegramCallbackData(TelegramCallbackAction.ResendDelivery, DeliveryId: id), TelegramCallbacks.Parse(TelegramCallbacks.ResendDelivery(id)));
        Assert.Null(TelegramCallbacks.Parse("dx:not-a-guid"));
        Assert.Null(TelegramCallbacks.Parse("dr:" + id.ToString("N").ToUpperInvariant()));
    }
}
