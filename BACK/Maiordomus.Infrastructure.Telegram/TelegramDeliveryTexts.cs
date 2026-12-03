using System.Globalization;
using System.Text;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// What the chat shows about text on its way into a terminal tab (the delivery outbox): one message per waiting text,
/// edited as its state changes. Pure functions, so the wording is tested without Telegram. The text itself is shown only
/// as a short preview of its first line.
/// </summary>
public static class TelegramDeliveryTexts
{
    public const string CancelButton = "✖ Cancelar envío";
    public const string ResendButton = "🔁 Reenviar";
    public const int MaxListed = 10;
    private const int PreviewLength = 60;

    public static string Queued => "Queued — I'll send it when the prompt closes.";

    /// <param name="tabTitle">The tab's title when known, else its id.</param>
    /// <param name="prompt">The prompt open in the tab, for a busy tab: its reason is shown.</param>
    public static string Text(TerminalDelivery delivery, TerminalDeliveryNotice notice, string tabTitle, BridgeNeedsYou? prompt)
    {
        var where = $"{tabTitle} on {delivery.Machine}";
        var quote = Preview(delivery.Text);
        return notice switch
        {
            TerminalDeliveryNotice.Delivered => $"✅ Delivered to {where}: {quote}",
            TerminalDeliveryNotice.Expired => $"⌛ Not delivered to {where} within 24 hours, so it was dropped: {quote}",
            TerminalDeliveryNotice.Failed => $"❌ {where} refused this text as invalid: {quote}",
            TerminalDeliveryNotice.Cancelled when delivery.Uncertain =>
                $"✖ Cancelled: not sent to {where} again, but an earlier attempt may already have typed it: {quote}",
            TerminalDeliveryNotice.Cancelled => $"✖ Cancelled, not sent to {where}: {quote}",
            TerminalDeliveryNotice.NeedsAttention when delivery.LastError == TerminalDeliveryReason.Dropped =>
                $"⚠️ Typed into {where} but not sent: a prompt opened before Enter.{PromptLine(prompt)}\n{quote}\n" +
                $"Answer the prompt, then press {ResendButton} (or Enter at the computer).",
            TerminalDeliveryNotice.NeedsAttention =>
                $"⚠️ {where} did not confirm this text, and that terminal cannot tell whether it was typed: {quote}\n" +
                $"Check the tab, then press {ResendButton} or {CancelButton}.",
            _ => QueuedText(delivery, where, quote, prompt),
        };
    }

    /// <summary>Cancel on every waiting text; the prompt's answers on a busy one; resend on one that needs the user.</summary>
    public static TelegramKeyboard Keyboard(TerminalDelivery delivery, TerminalDeliveryNotice notice, BridgeNeedsYou? prompt)
    {
        var rows = new List<IReadOnlyList<TelegramButton>>();
        var showPrompt = prompt is not null
            && (delivery.LastError == TerminalDeliveryReason.Busy || delivery.LastError == TerminalDeliveryReason.Dropped);
        switch (notice)
        {
            case TerminalDeliveryNotice.Queued:
                if (showPrompt)
                {
                    rows.AddRange(TelegramDashboard.NeedsYouKeyboard(prompt!, selected: true).Rows);
                }

                rows.Add([new TelegramButton(CancelButton, TelegramCallbacks.CancelDelivery(delivery.Id))]);
                break;
            case TerminalDeliveryNotice.NeedsAttention:
                if (showPrompt)
                {
                    rows.AddRange(TelegramDashboard.NeedsYouKeyboard(prompt!, selected: true).Rows);
                }

                rows.Add([new TelegramButton(ResendButton, TelegramCallbacks.ResendDelivery(delivery.Id)), new TelegramButton(CancelButton, TelegramCallbacks.CancelDelivery(delivery.Id))]);
                break;
        }

        return new TelegramKeyboard(rows);
    }

    /// <summary><c>/queue</c>: the user's waiting texts, oldest first, with one cancel button each.</summary>
    public static (string Text, TelegramKeyboard? Keyboard) List(IReadOnlyList<TerminalDelivery> waiting, Func<TerminalDelivery, string> tabTitle)
    {
        if (waiting.Count == 0)
        {
            return ("Nothing is waiting to be typed into your terminals.", null);
        }

        var text = new StringBuilder("📥 Waiting for your terminals:\n");
        var buttons = new List<TelegramButton>();
        for (var i = 0; i < waiting.Count && i < MaxListed; i++)
        {
            var d = waiting[i];
            var number = (i + 1).ToString(CultureInfo.InvariantCulture);
            text.Append(number).Append(". ").Append(tabTitle(d)).Append(" on ").Append(d.Machine).Append(" — ").Append(Why(d)).Append(": ").AppendLine(Preview(d.Text));
            buttons.Add(new TelegramButton($"✖ {number}", TelegramCallbacks.CancelDelivery(d.Id)));
        }

        if (waiting.Count > MaxListed)
        {
            text.Append("…and ").Append((waiting.Count - MaxListed).ToString(CultureInfo.InvariantCulture)).AppendLine(" more.");
        }

        return (text.ToString().TrimEnd(), new TelegramKeyboard([.. buttons.Chunk(5).Select(c => (IReadOnlyList<TelegramButton>)c)]));
    }

    /// <summary>The first line of the text, cut, in quotes.</summary>
    public static string Preview(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        var more = line.Length > PreviewLength || text.Contains('\n');
        if (line.Length > PreviewLength)
        {
            line = line[..(char.IsHighSurrogate(line[PreviewLength - 1]) ? PreviewLength - 1 : PreviewLength)];
        }

        return $"“{line}{(more ? "…" : string.Empty)}”";
    }

    private static string QueuedText(TerminalDelivery delivery, string where, string quote, BridgeNeedsYou? prompt) => delivery.LastError switch
    {
        TerminalDeliveryReason.Busy => $"❗ {where} needs you{PromptLine(prompt, inline: true)}\n📥 {Queued}\n{quote}",
        TerminalDeliveryReason.Offline => $"📥 {delivery.Machine} is offline (no connection). Queued: I'll type it into {where} as soon as it reconnects.\n{quote}",
        TerminalDeliveryReason.NoTerminal => $"📥 The terminal is not running on {delivery.Machine}. Queued: I'll type it into {where} once it is open again.\n{quote}",
        TerminalDeliveryReason.WorkOff => $"📥 Work is off. Queued for {where}: /workon sends it.\n{quote}",
        TerminalDeliveryReason.TabGone => $"📥 {where} is not open any more. Queued until that tab, or another tab of the same project, is back.\n{quote}",
        TerminalDeliveryReason.RemoteDisabled => $"📥 Remote control is off for {where}. Queued until it is turned back on.\n{quote}",
        TerminalDeliveryReason.NoClaude => $"📥 No Claude runs in {where}. Queued until one does.\n{quote}",
        TerminalDeliveryReason.Timeout or TerminalDeliveryReason.Unreachable =>
            $"📥 {where} did not confirm this text. Queued: I'll retry it, and that terminal never types it twice.\n{quote}",
        TerminalDeliveryReason.Behind => $"📥 Queued for {where}, right after the text sent before it.\n{quote}",
        _ => $"📥 {where} could not take this text. Queued: I'll retry it.\n{quote}",
    };

    private static string Why(TerminalDelivery delivery) => delivery.Status == TerminalDeliveryStatus.Attention ? "needs you" : delivery.LastError switch
    {
        TerminalDeliveryReason.Offline => "PC offline",
        TerminalDeliveryReason.NoTerminal => "terminal not running",
        TerminalDeliveryReason.WorkOff => "Work is off",
        TerminalDeliveryReason.TabGone => "tab closed",
        TerminalDeliveryReason.RemoteDisabled => "remote control off",
        TerminalDeliveryReason.NoClaude => "no Claude in the tab",
        TerminalDeliveryReason.Busy => "a prompt is open",
        TerminalDeliveryReason.Behind => "after an earlier text",
        null => "sending",
        _ => "retrying",
    };

    private static string PromptLine(BridgeNeedsYou? prompt, bool inline = false) =>
        prompt is null || string.IsNullOrWhiteSpace(prompt.Reason) ? (inline ? "." : string.Empty)
        : inline ? $": {prompt.Reason}" : $"\nPrompt: {prompt.Reason}";
}
