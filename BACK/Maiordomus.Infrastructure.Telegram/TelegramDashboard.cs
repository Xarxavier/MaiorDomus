using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Workspace;
using Maiordomus.Shared;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>A topic the dashboard links to: the project last opened from it.</summary>
public sealed record TopicLink(string Title, string Url);

/// <summary>
/// Renders the live dashboard (one pinned message per user, edited in place) and the bot's other
/// workspace messages. Pure functions of the resolved <see cref="WorkspaceView"/>, so what the user sees
/// is tested without Telegram. Plain text: titles come from the user's terminal and are never parsed.
/// </summary>
public static class TelegramDashboard
{
    public const string WorkButton = "🛠️ Trabajo";
    public const string HomeButton = "🏠 Asistente";
    public const string ClearButton = "🧹 Clear";
    public const string RefreshButton = "🔄";
    public const string GoToButton = "▶ Ir a esta pestaña";
    public const string EscapeButton = "✖ Esc";
    public const string OpenTopicPrefix = "↗ Abrir ";

    private const int MachinesPerRow = 3;
    private const int TabsPerRow = 2;
    private const int OptionsPerRow = 3;
    private const int MaxButtonTitle = 24;

    public static string StateIcon(BridgeTabState state) => state switch
    {
        BridgeTabState.Working => "⏳",
        BridgeTabState.Idle => "✅",
        BridgeTabState.Waiting => "❗",
        _ => "💤",
    };

    public static (string Text, TelegramKeyboard Keyboard) Render(WorkspaceView view) => (Text(view), Keyboard(view));

    public static string Text(WorkspaceView view)
    {
        var text = new StringBuilder();
        text.Append("🖥️ Maiordomus · ").AppendLine(view switch
        {
            { Asleep: true } => "😴 Asleep",
            { Mode: WorkspaceMode.Work } => "🛠️ Work mode",
            { WorkEnabled: false } => "🏠 Assistant mode · Work off",
            _ => "🏠 Assistant mode",
        });
        if (view.Asleep)
        {
            text.Append("The assistant is asleep: your PCs are disconnected. /wake wakes it up.");
            return text.ToString();
        }

        if (view.Machines.Count == 0)
        {
            text.Append("No agent has connected yet. Install it from your Maiordomus panel.");
            return text.ToString();
        }

        text.AppendLine().AppendLine("PCs:");
        foreach (var machine in view.Machines)
        {
            text.Append(Selected(view.Machine?.Name == machine.Name))
                .Append(machine.Online ? "🟢 " : "⚪ ")
                .Append(machine.Name)
                .AppendLine(machine.Online ? machine.BridgeAvailable ? " (terminal)" : string.Empty : " (offline)");
        }

        if (view.Machine is { BridgeAvailable: true } current)
        {
            text.AppendLine().Append("Tabs on ").Append(current.Name).AppendLine(":");
            if (current.Tabs.Count == 0)
            {
                text.AppendLine("(no tabs)");
            }

            foreach (var tab in current.Tabs)
            {
                text.Append(Selected(view.Tab?.TabId == tab.TabId)).Append(StateIcon(tab.State)).Append(' ').Append(TitleOf(tab));
                if (tab.State == BridgeTabState.Waiting && tab.Reason is { Length: > 0 } reason)
                {
                    text.Append(": ").Append(reason);
                }

                if (!tab.Remote)
                {
                    text.Append(" (remote off)");
                }

                text.AppendLine();
            }
        }

        text.AppendLine().Append(view.Mode switch
        {
            WorkspaceMode.Work when view.Machine is not { Online: true } => "Your terminal PC is offline. 🏠 Asistente switches back to the assistant.",
            WorkspaceMode.Work when view.Tab is null => "Pick a tab: your messages will be typed into it.",
            WorkspaceMode.Work => $"Your messages are typed into {TitleOf(view.Tab!)}.",
            _ => "Your messages go to the assistant: finances, notes, reminders, memory.",
        });
        return text.ToString();
    }

    public static TelegramKeyboard Keyboard(WorkspaceView view)
    {
        if (view.Asleep)
        {
            return new TelegramKeyboard([[new TelegramButton(RefreshButton, TelegramCallbacks.Refresh)]]);
        }

        var rows = new List<IReadOnlyList<TelegramButton>>();
        foreach (var chunk in view.Machines.Chunk(MachinesPerRow))
        {
            rows.Add([.. chunk.Select(m => new TelegramButton(
                $"{Selected(view.Machine?.Name == m.Name)}{(m.Online ? "🟢" : "⚪")} {m.Name}", TelegramCallbacks.SelectMachine(m.Name)))]);
        }

        if (view.Machine is { BridgeAvailable: true } current)
        {
            foreach (var chunk in current.Tabs.Chunk(TabsPerRow))
            {
                rows.Add([.. chunk.Select(t => new TelegramButton(
                    $"{Selected(view.Tab?.TabId == t.TabId)}{StateIcon(t.State)} {BridgeRules.Clean(TitleOf(t), MaxButtonTitle)}", TelegramCallbacks.SelectTab(t.TabId)))]);
            }
        }

        var actions = new List<TelegramButton>();
        if (view.Mode == WorkspaceMode.Work)
        {
            actions.Add(new TelegramButton(HomeButton, TelegramCallbacks.Home));
        }
        else if (view.WorkAvailable)
        {
            actions.Add(new TelegramButton(WorkButton, TelegramCallbacks.Work));
        }

        actions.Add(new TelegramButton(ClearButton, TelegramCallbacks.Clear));
        actions.Add(new TelegramButton(RefreshButton, TelegramCallbacks.Refresh));
        rows.Add(actions);
        return new TelegramKeyboard(rows);
    }

    /// <summary>
    /// The dashboard in topic mode: PCs, then the projects open on the selected PC. A project button opens the
    /// project in its own topic; once opened, <paramref name="opened"/> adds a link that jumps to that topic.
    /// </summary>
    public static (string Text, TelegramKeyboard Keyboard) RenderTopics(WorkspaceView view, TopicLink? opened) =>
        (TopicsText(view), TopicsKeyboard(view, opened));

    public static string TopicsText(WorkspaceView view)
    {
        var text = new StringBuilder();
        text.Append("🖥️ Maiordomus · ").AppendLine(view switch
        {
            { Asleep: true } => "😴 Asleep",
            { WorkEnabled: false } => "🗂️ Topics · Work off",
            _ => "🗂️ Topics",
        });
        if (view.Asleep)
        {
            text.Append("The assistant is asleep: your PCs are disconnected. /wake wakes it up.");
            return text.ToString();
        }

        if (view.Machines.Count == 0)
        {
            text.Append("No agent has connected yet. Install it from your Maiordomus panel.");
            return text.ToString();
        }

        text.AppendLine().AppendLine("PCs:");
        foreach (var machine in view.Machines)
        {
            text.Append(Selected(view.Machine?.Name == machine.Name))
                .Append(machine.Online ? "🟢 " : "⚪ ")
                .Append(machine.Name)
                .AppendLine(machine.Online ? machine.BridgeAvailable ? " (terminal)" : string.Empty : " (offline)");
        }

        if (view.Machine is { BridgeAvailable: true } current)
        {
            text.AppendLine().Append("Projects on ").Append(current.Name).AppendLine(":");
            var projects = WorkspaceProjects.On(current);
            if (projects.Count == 0)
            {
                text.AppendLine("(no tabs)");
            }

            foreach (var project in projects)
            {
                text.Append(StateIcon(StateOf(project))).Append(' ').Append(project.Title);
                if (project.Tabs.Count > 1)
                {
                    text.Append(" (").Append(project.Tabs.Count.ToString(CultureInfo.InvariantCulture)).Append(" tabs)");
                }

                text.AppendLine();
            }
        }

        text.AppendLine().Append("Pick a PC, then a project: each project has its own topic. Write in ")
            .Append(TelegramTopics.AssistantTitle).Append(" to talk to the assistant.");
        return text.ToString();
    }

    public static TelegramKeyboard TopicsKeyboard(WorkspaceView view, TopicLink? opened)
    {
        if (view.Asleep)
        {
            return new TelegramKeyboard([[new TelegramButton(RefreshButton, TelegramCallbacks.Refresh)]]);
        }

        var rows = new List<IReadOnlyList<TelegramButton>>();
        foreach (var chunk in view.Machines.Chunk(MachinesPerRow))
        {
            rows.Add([.. chunk.Select(m => new TelegramButton(
                $"{Selected(view.Machine?.Name == m.Name)}{(m.Online ? "🟢" : "⚪")} {m.Name}", TelegramCallbacks.SelectMachine(m.Name)))]);
        }

        if (view.Machine is { BridgeAvailable: true } current)
        {
            foreach (var chunk in WorkspaceProjects.On(current).Chunk(TabsPerRow))
            {
                rows.Add([.. chunk.Select(p => new TelegramButton(
                    $"{StateIcon(StateOf(p))} {BridgeRules.Clean(p.Title, MaxButtonTitle)}", TelegramCallbacks.OpenProject(current.Name, p.Key)))]);
            }
        }

        if (opened is not null)
        {
            rows.Add([new TelegramButton(OpenTopicPrefix + BridgeRules.Clean(opened.Title, MaxButtonTitle), string.Empty, opened.Url)]);
        }

        rows.Add([new TelegramButton(ClearButton, TelegramCallbacks.Clear), new TelegramButton(RefreshButton, TelegramCallbacks.Refresh)]);
        return new TelegramKeyboard(rows);
    }

    /// <summary>The PCs a project is open on, the chosen one marked: pressing another sends the project's text there.</summary>
    public static TelegramKeyboard MachineSwitchKeyboard(string projectKey, IReadOnlyList<MachinePresence> machines, string? chosen) =>
        new([.. machines.Chunk(MachinesPerRow).Select(chunk => (IReadOnlyList<TelegramButton>)[.. chunk.Select(m =>
            new TelegramButton($"{(m.Name == chosen ? "✓ " : string.Empty)}💻 {m.Name}", TelegramCallbacks.SwitchMachine(projectKey, m.Name)))])]);

    /// <summary>The most pressing state of a project's tabs: waiting, then working, then idle.</summary>
    public static BridgeTabState StateOf(WorkspaceProject project) =>
        project.Tabs.Any(t => t.State == BridgeTabState.Waiting) ? BridgeTabState.Waiting
        : project.Tabs.Any(t => t.State == BridgeTabState.Working) ? BridgeTabState.Working
        : project.Tabs.Any(t => t.State == BridgeTabState.Idle) ? BridgeTabState.Idle
        : BridgeTabState.None;

    /// <summary>The longest tab title in the label of an echoed prompt.</summary>
    public const int MaxEchoTabTitle = 64;

    /// <summary>Header of a finished turn; the assistant text follows it.</summary>
    public static string TurnFinished(BridgeTurnFinished turn)
    {
        var header = $"✅ {turn.Machine} · {TitleOr(turn.Title, turn.TabId)} ({Duration(turn.DurationMs)})";
        return string.IsNullOrWhiteSpace(turn.Text) ? header : $"{header}\n\n{turn.Text}";
    }

    /// <summary>
    /// The user's own message that started a turn, typed at the computer: a label naming the machine and the tab (its title,
    /// cleaned of control and format characters, cut to <see cref="MaxEchoTabTitle"/>; the same in topic and single-chat mode),
    /// then the message as a quote (never parsed as formatting), then <see cref="TelegramBotTexts.Truncated"/> when the terminal
    /// cut it. Secret-shaped parts are replaced by <see cref="SecretMasker.Mask"/> first (the agent already masks; this is the
    /// second net), and <see cref="TelegramBotTexts.SomeValuesHidden"/> says so. Always one message: a prompt of 4 000 code points
    /// can exceed Telegram's 4 096 UTF-16 units (emoji, other astral characters), so the quote is then cut further, keeping its
    /// start, and marked truncated too.
    /// </summary>
    public static TelegramQuotedText PromptEcho(BridgeTurnFinished turn, BridgeTurnPrompt prompt)
    {
        var tab = BridgeRules.Clean(BridgeRules.WithoutFormatCharacters(TitleOr(turn.Title, turn.TabId)), MaxEchoTabTitle);
        var header = TelegramBotTexts.YouFrom(turn.Machine, tab) + "\n";

        // A mask already in the text is the agent's (agent 0.7.1 masks before forwarding): it hid something too.
        var (quote, masked) = SecretMasker.MaskSecrets(prompt.Text, prompt.Truncated);
        masked |= quote.Contains(SecretMasker.Mask, StringComparison.Ordinal);

        // Telegram trims trailing whitespace from a message, which would leave the quote running past the text's end.
        quote = quote.TrimEnd();
        var truncated = prompt.Truncated;
        if (header.Length + quote.Length + Footer(truncated, masked).Length > TelegramText.MaxLength)
        {
            var room = TelegramText.MaxLength - header.Length - Footer(truncated: true, masked).Length;
            quote = quote[..(char.IsHighSurrogate(quote[room - 1]) ? room - 1 : room)];
            truncated = true;
        }

        return new TelegramQuotedText(header + quote + Footer(truncated, masked), header.Length, quote.Length);
    }

    /// <summary>What follows the quote: nothing, or one line saying it was cut and/or had values hidden.</summary>
    private static string Footer(bool truncated, bool masked) => (truncated, masked) switch
    {
        (true, true) => "\n" + TelegramBotTexts.Truncated + " " + TelegramBotTexts.SomeValuesHidden,
        (true, false) => "\n" + TelegramBotTexts.Truncated,
        (false, true) => "\n" + TelegramBotTexts.SomeValuesHidden,
        _ => string.Empty,
    };

    public static string NeedsYou(BridgeNeedsYou request) =>
        $"❗ {request.Machine} · {TitleOr(request.Title, request.TabId)} needs you" +
        (string.IsNullOrWhiteSpace(request.Reason) ? "." : $": {request.Reason}");

    /// <summary>Option buttons answer the prompt; Esc is always offered so the user can back out.</summary>
    public static TelegramKeyboard NeedsYouKeyboard(BridgeNeedsYou request, bool selected)
    {
        var rows = new List<IReadOnlyList<TelegramButton>>();
        var options = request.Options.Where(o => o.Choice != BridgeRules.EscapeChoice).ToList();
        foreach (var chunk in options.Chunk(OptionsPerRow))
        {
            rows.Add([.. chunk.Select(o => new TelegramButton(o.Label, TelegramCallbacks.Answer(request.Machine, request.TabId, o.Choice)))]);
        }

        var last = new List<TelegramButton> { new(EscapeButton, TelegramCallbacks.Answer(request.Machine, request.TabId, BridgeRules.EscapeChoice)) };
        if (!selected)
        {
            last.Add(new TelegramButton(GoToButton, TelegramCallbacks.GoTo(request.Machine, request.TabId)));
        }

        rows.Add(last);
        return new TelegramKeyboard(rows);
    }

    /// <summary>A terminal typed text but skipped its Enter because a prompt opened, for text the outbox no longer tracks.</summary>
    public static string SendDropped(BridgeSendDropped dropped, BridgeNeedsYou? prompt) =>
        $"⚠️ {dropped.Machine} · {TitleOr(dropped.Title, dropped.TabId)}: your text was typed but not sent, because a prompt opened before Enter." +
        (prompt is null || string.IsNullOrWhiteSpace(prompt.Reason) ? string.Empty : $"\nPrompt: {prompt.Reason}") +
        "\nAnswer the prompt, then press Enter at the computer or send the text again.";

    public static TelegramKeyboard GoToKeyboard(string machine, string tabId) =>
        new([[new TelegramButton(GoToButton, TelegramCallbacks.GoTo(machine, tabId))]]);

    public static string CommandFailed(BridgeCommandFailed failure) =>
        $"⚠️ {failure.Machine}: " + failure.Error switch
        {
            "unknown_tab" => "that tab is gone. /tabs shows the current ones.",
            "remote_disabled" => "remote control is turned off for that tab in the terminal.",
            "no_claude" => "no Claude runs in that tab.",
            "busy" => "Claude is busy in that tab; try again when it finishes.",
            "invalid" => "the terminal refused that request.",
            "bridge_unavailable" => "the terminal of that tab is not reachable.",
            "timeout" => "the terminal did not answer.",
            _ => "the terminal could not do that.",
        };

    public static string Duration(long milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        return duration.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)duration.TotalHours}h {duration.Minutes:00}m")
            : duration.TotalMinutes >= 1
                ? string.Create(CultureInfo.InvariantCulture, $"{duration.Minutes}m {duration.Seconds:00}s")
                : string.Create(CultureInfo.InvariantCulture, $"{duration.Seconds}s");
    }

    public static string TitleOf(BridgeTab tab) => TitleOr(tab.Title, tab.TabId);

    private static string TitleOr(string title, string tabId) => string.IsNullOrWhiteSpace(title) ? tabId : title;

    private static string Selected(bool selected) => selected ? "▶ " : string.Empty;
}
