namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// Chat text on its way into one of the user's terminal tabs (the delivery outbox, see <c>TerminalOutbox</c>).
/// Stored before anything is sent, so it is never lost to an offline agent, a closed terminal, a busy tab or a
/// server restart; delivered in order (<see cref="CreatedAt"/>, then <see cref="Id"/>) per user, machine and tab.
/// <see cref="Id"/> is also the delivery id a terminal uses to type it at most once.
/// </summary>
public class TerminalDelivery
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Machine { get; set; } = string.Empty;
    public string TabId { get; set; } = string.Empty;

    /// <summary>The project of the tab when it was queued: a restarted terminal's new tab of the same project can still get the text.</summary>
    public string? ProjectKey { get; set; }

    public string Text { get; set; } = string.Empty;

    /// <summary>One of <see cref="TerminalDeliveryStatus"/>.</summary>
    public string Status { get; set; } = TerminalDeliveryStatus.Pending;

    /// <summary>How many times it was sent to the terminal.</summary>
    public int Attempts { get; set; }

    /// <summary>
    /// An attempt may already have typed it (no answer came, or it was typed without Enter). Only the same tab's terminal can
    /// tell a repeat by its delivery id, so it is never sent again on its own to another tab; the user's resend clears it.
    /// </summary>
    public bool Uncertain { get; set; }

    /// <summary>Why it is still waiting or failed: one of <see cref="TerminalDeliveryReason"/>.</summary>
    public string? LastError { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>The chat adapter's opaque reference to the message showing this delivery's state; null when none was posted.</summary>
    public string? NoticeRef { get; set; }
}

public static class TerminalDeliveryStatus
{
    /// <summary>Waiting for its turn, for the machine, the terminal or the tab.</summary>
    public const string Pending = "pending";

    /// <summary>Sent to the agent; the answer has not come back yet.</summary>
    public const string Sending = "sending";

    /// <summary>Needs the user (typed but not submitted, or an unconfirmable timeout); it blocks the tab's queue until resent or cancelled.</summary>
    public const string Attention = "attention";

    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string Expired = "expired";
    public const string Cancelled = "cancelled";

    public static readonly IReadOnlyList<string> Active = [Pending, Sending, Attention];
}

/// <summary>Why a delivery waits or failed (<see cref="TerminalDelivery.LastError"/>).</summary>
public static class TerminalDeliveryReason
{
    public const string Offline = "offline";
    public const string NoTerminal = "no_terminal";
    public const string WorkOff = "work_off";
    public const string TabGone = "tab_gone";
    public const string RemoteDisabled = "remote_disabled";
    public const string NoClaude = "no_claude";
    public const string Busy = "busy";
    public const string Timeout = "timeout";
    public const string Unreachable = "bridge_unavailable";
    public const string Error = "error";
    public const string Invalid = "invalid";

    /// <summary>An earlier text for the same tab goes first.</summary>
    public const string Behind = "behind";

    /// <summary>The terminal typed it but skipped Enter because a prompt opened (<c>send_dropped</c>).</summary>
    public const string Dropped = "dropped";
}
