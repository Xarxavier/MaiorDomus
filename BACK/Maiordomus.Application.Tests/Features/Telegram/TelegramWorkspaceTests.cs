using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Time.Testing;
using static Maiordomus.Application.Tests.Features.Telegram.TelegramUpdateHandlerTests;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramWorkspaceTests
{
    private const long AnaChat = 100;
    private const int Dashboard = 77;
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();
    private readonly TelegramWorkspace _workspace;

    public TelegramWorkspaceTests()
    {
        _workspace = TelegramUpdateHandlerTests.Workspace(_db, _time, _telegram, _relay);
        _relay.Machines[Ana] = [TelegramDashboardTests.Desk, TelegramDashboardTests.Laptop];
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task LinkAsync(int? dashboard = Dashboard) =>
        _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = AnaChat, LinkedAt = TestClock.DefaultStart, DashboardMessageId = dashboard });

    private async Task SelectAsync(WorkspaceMode mode, string? machine, string? tab) =>
        await new SaveSelectionHandler(_db.New(), _time).ExecuteAsync(Ct, new SaveSelectionRequest(Ana, mode, machine, tab));

    [Fact]
    public async Task Refreshes_edit_the_dashboard_at_most_once_per_second_with_the_latest_state()
    {
        await LinkAsync();

        await _workspace.RefreshAsync(Ana);
        var second = _workspace.RefreshAsync(Ana);
        var third = _workspace.RefreshAsync(Ana);
        await SelectAsync(WorkspaceMode.Work, "desk", "12-2");

        Assert.Same(second, third);
        Assert.Single(_telegram.Edits);
        _time.Advance(TelegramWorkspace.MinEditInterval);
        await second;

        Assert.Equal(2, _telegram.Edits.Count);
        Assert.All(_telegram.Edits, e => Assert.Equal((AnaChat, Dashboard), (e.ChatId, e.MessageId)));
        Assert.Contains("Your messages are typed into web.", _telegram.Edits[1].Text);
    }

    [Fact]
    public async Task After_a_quiet_second_the_next_refresh_edits_at_once()
    {
        await LinkAsync();
        await _workspace.RefreshAsync(Ana);
        _time.Advance(TimeSpan.FromSeconds(5));

        await _workspace.RefreshAsync(Ana);

        Assert.Equal(2, _telegram.Edits.Count);
    }

    [Fact]
    public async Task An_unmodified_dashboard_is_fine_and_sends_nothing_new()
    {
        await LinkAsync();
        _telegram.EditResult = TelegramEditResult.NotModified;

        await _workspace.RefreshAsync(Ana);

        Assert.Single(_telegram.Edits);
        Assert.Empty(_telegram.WithKeyboard);
    }

    [Fact]
    public async Task A_dashboard_that_is_gone_is_sent_again_pinned_and_remembered()
    {
        await LinkAsync();
        _telegram.EditResult = TelegramEditResult.Gone;

        await _workspace.RefreshAsync(Ana);

        var sent = Assert.Single(_telegram.WithKeyboard);
        Assert.Equal([(AnaChat, sent.MessageId)], _telegram.Pins);
        Assert.Equal(sent.MessageId, Assert.Single(await _db.AllAsync<TelegramLink>()).DashboardMessageId);
    }

    [Fact]
    public async Task Without_a_dashboard_nothing_is_edited_or_posted()
    {
        await LinkAsync(dashboard: null);

        await _workspace.RefreshAsync(Ana);

        Assert.Empty(_telegram.Edits);
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public async Task Sending_the_dashboard_pins_it_and_makes_it_the_one_edited()
    {
        await LinkAsync(dashboard: null);

        await _workspace.SendDashboardAsync(Ana, AnaChat, Ct);

        var sent = Assert.Single(_telegram.WithKeyboard);
        Assert.StartsWith("🖥️ Maiordomus", sent.Text);
        Assert.Equal([(AnaChat, sent.MessageId)], _telegram.Pins);
        Assert.Equal(sent.MessageId, Assert.Single(await _db.AllAsync<TelegramLink>()).DashboardMessageId);
    }

    [Fact]
    public async Task A_finished_turn_of_another_tab_comes_with_a_button_to_go_there()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-1");

        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-2", "web", 65_000, "All tests pass."), Ct);

        var sent = Assert.Single(_telegram.WithKeyboard);
        Assert.Equal("✅ desk · web (1m 05s)\n\nAll tests pass.", sent.Text);
        Assert.Equal(TelegramCallbacks.GoTo("desk", "12-2"), Assert.Single(sent.Keyboard.Rows.SelectMany(r => r)).Data);
    }

    [Fact]
    public async Task Without_topics_a_prompt_typed_at_the_computer_is_quoted_in_the_chat_before_the_reply()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-1");

        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-2", "web", 1_000, "Done.",
            new BridgeTurnPrompt("run the tests", false, BridgeTurnPrompt.Terminal)), Ct);

        Assert.Equal(["🗣 You · from desk · web\nrun the tests", "✅ desk · web (1s)\n\nDone."], _telegram.Sent.Select(s => s.Text));
        var (chat, thread, echo) = Assert.Single(_telegram.Quoted);
        Assert.Equal((AnaChat, (int?)null), (chat, thread));
        Assert.Equal("run the tests", echo.Text.Substring(echo.QuoteOffset, echo.QuoteLength));
    }

    [Fact]
    public async Task The_selected_tabs_answer_is_split_to_telegrams_size_without_a_button()
    {
        await LinkAsync();
        await SelectAsync(WorkspaceMode.Work, "desk", "12-1");

        await _workspace.TurnFinishedAsync(Ana, new BridgeTurnFinished("desk", "12-1", "api", 1_000, new string('x', 6_000)), Ct);

        Assert.Equal(2, _telegram.Sent.Count);
        Assert.Empty(_telegram.WithKeyboard);
        Assert.All(_telegram.Sent, s => Assert.True(s.Text.Length <= TelegramText.MaxLength));
    }

    [Fact]
    public async Task A_failed_command_tells_the_user_in_plain_words()
    {
        await LinkAsync();

        await _workspace.CommandFailedAsync(Ana, new BridgeCommandFailed("desk", "12-1", BridgeCommandKind.SendText, "remote_disabled"), Ct);

        Assert.Equal("⚠️ desk: remote control is turned off for that tab in the terminal.", Assert.Single(_telegram.Sent).Text);
    }
}
