using Maiordomus.Agent.Infrastructure.Vault;

namespace Maiordomus.Agent.Infrastructure.Mail;

internal sealed record MailSearchCriteria(string? Text, string? From, DateOnly? Since, bool UnreadOnly);

/// <param name="Sender">The envelope sender (display name and address), for spoofing checks.</param>
/// <param name="AttachmentNames">From the message structure, for risky-attachment checks before opening it.</param>
/// <param name="SnippetUnchecked">
/// The message has an HTML part (or no known structure): its preview may come from HTML (unchecked for hidden text) or
/// from a text/plain alternative that need not match what the reader sees, so it is not shown.
/// </param>
internal sealed record MailSummary(
    uint Uid,
    DateTimeOffset? Date,
    string From,
    string Subject,
    string Snippet,
    bool Seen,
    MailSender? Sender = null,
    IReadOnlyList<string>? ReplyTo = null,
    IReadOnlyList<string>? AttachmentNames = null,
    bool SnippetUnchecked = false);

/// <param name="Size">Encoded size reported by the server, in bytes; null when it did not say.</param>
internal sealed record MailAttachmentInfo(string Name, long? Size);

/// <param name="Body">The text part as sent (HTML when <paramref name="BodyIsHtml"/>); empty when the message has none.</param>
/// <param name="BodyOmitted">Why the body is not shown (too large to download), or null.</param>
/// <param name="AlternativeText">The text/plain alternative of an HTML body, for comparison only; null when there is none.</param>
internal sealed record MailMessageView(
    uint Uid,
    DateTimeOffset? Date,
    string From,
    string To,
    string Cc,
    string Subject,
    bool Seen,
    string Body,
    bool BodyIsHtml,
    string? BodyOmitted,
    IReadOnlyList<MailAttachmentInfo> Attachments,
    MailSender? Sender = null,
    IReadOnlyList<string>? ReplyTo = null,
    string? AlternativeText = null);

/// <summary>
/// A logged-in, strictly read-only connection to one mailbox. The interface has no operation that changes the mailbox:
/// no flags, no move, no delete, no append, no send. Implementations open folders read-only (IMAP EXAMINE) and fetch
/// with peek semantics, so reading never marks a message as seen.
/// </summary>
internal interface IMailSession : IAsyncDisposable
{
    Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct);

    /// <summary>The newest <paramref name="limit"/> matching messages, newest first.</summary>
    Task<IReadOnlyList<MailSummary>> SearchAsync(string folder, MailSearchCriteria criteria, int limit, CancellationToken ct);

    /// <summary>The message, or null when <paramref name="uid"/> does not exist in <paramref name="folder"/>.</summary>
    Task<MailMessageView?> ReadAsync(string folder, uint uid, CancellationToken ct);
}

internal interface IMailConnector
{
    /// <summary>Connects and logs in. Throws <see cref="MailAccessException"/> with a message safe to show.</summary>
    Task<IMailSession> ConnectAsync(MailAccount account, CancellationToken ct);
}

/// <summary>A mail server problem, with a message that names no secret and can be shown to the user or to Claude.</summary>
internal sealed class MailAccessException(string message) : Exception(message);
