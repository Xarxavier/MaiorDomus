using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Application.Common.Abstractions;

public enum TerminalDeliveryNotice
{
    /// <summary>Waiting; <see cref="TerminalDelivery.LastError"/> says why (offline, busy, behind an earlier text...).</summary>
    Queued,

    /// <summary>Typed in after having been queued (an immediate delivery shows nothing).</summary>
    Delivered,

    /// <summary>The user must decide: typed but not submitted, or a timeout that cannot be retried safely.</summary>
    NeedsAttention,

    Expired,
    Failed,
    Cancelled,
}

/// <summary>
/// How the delivery outbox tells the user about chat text on its way to a terminal tab. Implemented by the chat
/// adapter (Telegram), which decides the wording and buttons.
/// </summary>
public interface ITerminalDeliveryNotices
{
    /// <summary>
    /// Shows the delivery's state: edits the message in <see cref="TerminalDelivery.NoticeRef"/> when there is one,
    /// else posts a new message. Returns the reference of the message now showing it (stored on the delivery), or null.
    /// </summary>
    Task<string?> ShowAsync(TerminalDelivery delivery, TerminalDeliveryNotice notice, CancellationToken ct);

    /// <summary>A terminal reported <c>send_dropped</c> for text that is not (or no longer) in the outbox.</summary>
    Task SendDroppedAsync(Guid userId, BridgeSendDropped dropped, CancellationToken ct);
}
