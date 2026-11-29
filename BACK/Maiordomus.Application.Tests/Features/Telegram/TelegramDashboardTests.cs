using System.Text;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Workspace;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Infrastructure.Telegram;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramDashboardTests
{
    private static readonly DateTimeOffset Seen = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);

    public static readonly MachinePresence Desk = new("desk", true, Seen, "0.2.0", true,
    [
        new BridgeTab("12-1", "api", BridgeTabState.Working, true, true, null),
        new BridgeTab("12-2", "web", BridgeTabState.Idle, false, true, null),
        new BridgeTab("12-3", "infra", BridgeTabState.Waiting, false, true, "Permission: Bash(npm test)"),
        new BridgeTab("12-4", "", BridgeTabState.None, false, false, null),
    ]);

    public static readonly MachinePresence Laptop = new("laptop", false, Seen, "0.2.0", false, []);

    private static WorkspaceView View(WorkspaceMode mode, string? machine, string? tab, params MachinePresence[] machines) =>
        WorkspaceView.Resolve(new GetSelectionResponse(mode, machine, tab), machines);

    [Fact]
    public void Work_mode_shows_machines_tabs_with_state_icons_and_the_selection()
    {
        var (text, keyboard) = TelegramDashboard.Render(View(WorkspaceMode.Work, "desk", "12-1", Desk, Laptop));

        Assert.Equal(
            """
            🖥️ Maiordomus · 🛠️ Work mode

            PCs:
            ▶ 🟢 desk (terminal)
            ⚪ laptop (offline)

            Tabs on desk:
            ▶ ⏳ api
            ✅ web
            ❗ infra: Permission: Bash(npm test)
            💤 12-4 (remote off)

            Your messages are typed into api.
            """.ReplaceLineEndings("\n"),
            text.ReplaceLineEndings("\n"));
        Assert.Equal(["▶ 🟢 desk", "⚪ laptop"], keyboard.Rows[0].Select(b => b.Text));
        Assert.Equal(["▶ ⏳ api", "✅ web"], keyboard.Rows[1].Select(b => b.Text));
        Assert.Equal(["❗ infra", "💤 12-4"], keyboard.Rows[2].Select(b => b.Text));
        Assert.Equal([TelegramDashboard.HomeButton, TelegramDashboard.ClearButton, TelegramDashboard.RefreshButton], keyboard.Rows[3].Select(b => b.Text));
        Assert.Equal(TelegramCallbacks.SelectTab("12-2"), keyboard.Rows[1][1].Data);
    }

    [Fact]
    public void Assistant_mode_offers_work_only_when_a_terminal_is_online()
    {
        var withTerminal = TelegramDashboard.Keyboard(View(WorkspaceMode.Assistant, null, null, Desk));
        var withoutTerminal = TelegramDashboard.Keyboard(View(WorkspaceMode.Assistant, null, null, Laptop with { Online = true }));

        Assert.Equal(TelegramDashboard.WorkButton, withTerminal.Rows[^1][0].Text);
        Assert.DoesNotContain(withoutTerminal.Rows.SelectMany(r => r), b => b.Text == TelegramDashboard.WorkButton || b.Text == TelegramDashboard.HomeButton);
        Assert.Equal([TelegramDashboard.ClearButton, TelegramDashboard.RefreshButton], withoutTerminal.Rows[^1].Select(b => b.Text));
    }

    [Fact]
    public void Without_any_machine_the_dashboard_says_how_to_start()
    {
        var (text, keyboard) = TelegramDashboard.Render(View(WorkspaceMode.Assistant, null, null));

        Assert.Contains("No agent has connected yet", text);
        Assert.Single(keyboard.Rows);
    }

    [Fact]
    public void Every_button_fits_the_64_byte_callback_limit_and_parses_back()
    {
        var longMachine = new MachinePresence(new string('m', 64), true, Seen, null, true, [new BridgeTab(new string('t', 64), "x", BridgeTabState.Idle, false, true, null)]);
        var request = new BridgeNeedsYou(longMachine.Name, longMachine.Tabs[0].TabId, "x", "y", [new BridgeOption("1", "Yes")]);
        var buttons = TelegramDashboard.Keyboard(View(WorkspaceMode.Work, longMachine.Name, null, longMachine)).Rows
            .Concat(TelegramDashboard.NeedsYouKeyboard(request, selected: false).Rows)
            .SelectMany(r => r);

        Assert.All(buttons, b =>
        {
            Assert.True(Encoding.UTF8.GetByteCount(b.Data) <= TelegramCallbacks.MaxDataBytes, b.Data);
            Assert.NotNull(TelegramCallbacks.Parse(b.Data));
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("m:desk")]
    [InlineData("m:ABCDEF12")]
    [InlineData("a:0123abcd:0123abcd:7x")]
    [InlineData("x")]
    [InlineData("t:0123abcd:extra")]
    public void Forged_callback_data_parses_to_nothing(string? data)
    {
        Assert.Null(TelegramCallbacks.Parse(data));
    }

    [Fact]
    public void Needs_you_offers_the_options_escape_and_the_way_to_the_tab()
    {
        var request = new BridgeNeedsYou("desk", "12-3", "infra", "Permission: Bash(npm test)", [new BridgeOption("1", "Yes"), new BridgeOption("2", "No")]);

        var keyboard = TelegramDashboard.NeedsYouKeyboard(request, selected: false);

        Assert.Equal("❗ desk · infra needs you: Permission: Bash(npm test)", TelegramDashboard.NeedsYou(request));
        Assert.Equal(["Yes", "No"], keyboard.Rows[0].Select(b => b.Text));
        Assert.Equal(TelegramCallbacks.Answer("desk", "12-3", "2"), keyboard.Rows[0][1].Data);
        Assert.Equal([TelegramDashboard.EscapeButton, TelegramDashboard.GoToButton], keyboard.Rows[1].Select(b => b.Text));
    }

    [Theory]
    [InlineData(4_000, "4s")]
    [InlineData(125_000, "2m 05s")]
    [InlineData(3_900_000, "1h 05m")]
    public void Durations_read_naturally(long ms, string expected)
    {
        Assert.Equal(expected, TelegramDashboard.Duration(ms));
    }
}
