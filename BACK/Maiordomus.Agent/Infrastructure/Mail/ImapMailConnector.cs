using System.Net.Sockets;
using Maiordomus.Agent.Infrastructure.Vault;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace Maiordomus.Agent.Infrastructure.Mail;

/// <summary>
/// IMAP over MailKit, read-only by construction: folders are opened with <see cref="FolderAccess.ReadOnly"/> (IMAP
/// EXAMINE, under which the server must not change any flag), and every fetch MailKit issues for these calls uses
/// <c>BODY.PEEK</c>, which never sets <c>\Seen</c>. No code here stores flags, moves, deletes, appends or sends.
/// TLS is always on (implicit TLS or required STARTTLS) and the server certificate is validated by the platform.
/// </summary>
internal sealed class ImapMailConnector : IMailConnector
{
    /// <summary>Per network operation (connect, login, each command).</summary>
    public static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    public async Task<IMailSession> ConnectAsync(MailAccount account, CancellationToken ct)
    {
        var client = new ImapClient { Timeout = (int)OperationTimeout.TotalMilliseconds };
        try
        {
            var security = account.Security == MailAccounts.StartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.SslOnConnect;
            await client.ConnectAsync(account.Host, account.Port, security, ct);
            await client.AuthenticateAsync(account.Username, account.Password, ct);
            return new ImapMailSession(client);
        }
        catch (Exception ex) when (ImapMailSession.Describe(ex, account) is { } message)
        {
            client.Dispose();
            throw new MailAccessException(message);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}

internal sealed class ImapMailSession(ImapClient client) : IMailSession
{
    /// <summary>A text part bigger than this is not downloaded; the reader gets the headers and the attachment list.</summary>
    public const long MaxBodyOctets = 2 * 1024 * 1024;

    public const int MaxFolders = 500;

    private const int SnippetSource = 400;

    public async Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct)
    {
        try
        {
            var names = new List<string> { client.Inbox.FullName };
            foreach (var ns in client.PersonalNamespaces)
            {
                var folders = await client.GetFoldersAsync(ns, StatusItems.None, subscribedOnly: false, ct);
                names.AddRange(folders
                    .Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent))
                    .Select(f => f.FullName));
            }

            return names.Distinct(StringComparer.Ordinal).Take(MaxFolders).ToList();
        }
        catch (Exception ex) when (Describe(ex, account: null) is { } message)
        {
            throw new MailAccessException(message);
        }
    }

    public async Task<IReadOnlyList<MailSummary>> SearchAsync(string folder, MailSearchCriteria criteria, int limit, CancellationToken ct)
    {
        try
        {
            var mailbox = await OpenReadOnlyAsync(folder, ct);
            var uids = await mailbox.SearchAsync(Query(criteria), ct);
            var newest = Newest(uids.Select(u => u.Id), limit).Select(id => new UniqueId(id)).ToList();
            if (newest.Count == 0)
            {
                return [];
            }

            var request = new FetchRequest(
                MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags
                | MessageSummaryItems.InternalDate | MessageSummaryItems.PreviewText | MessageSummaryItems.BodyStructure);
            var summaries = await mailbox.FetchAsync(newest, request, ct);
            return summaries
                .OrderByDescending(s => s.UniqueId.Id)
                .Select(s => new MailSummary(
                    s.UniqueId.Id,
                    s.Envelope?.Date ?? s.InternalDate,
                    Addresses(s.Envelope?.From),
                    s.Envelope?.Subject ?? string.Empty,
                    Truncate(s.PreviewText ?? string.Empty, SnippetSource),
                    s.Flags?.HasFlag(MessageFlags.Seen) ?? false,
                    Sender(s.Envelope),
                    ReplyTo(s.Envelope),
                    s.Body is null ? [] : s.Attachments.Select(a => a.FileName ?? a.ContentType?.Name ?? string.Empty).Where(n => n.Length > 0).ToList(),
                    SnippetUnchecked: s.Body is null || s.HtmlBody is not null))
                .ToList();
        }
        catch (Exception ex) when (Describe(ex, account: null, folder) is { } message)
        {
            throw new MailAccessException(message);
        }
    }

    public async Task<MailMessageView?> ReadAsync(string folder, uint uid, CancellationToken ct)
    {
        try
        {
            var mailbox = await OpenReadOnlyAsync(folder, ct);
            var request = new FetchRequest(
                MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags
                | MessageSummaryItems.InternalDate | MessageSummaryItems.BodyStructure);
            var summary = (await mailbox.FetchAsync([new UniqueId(uid)], request, ct)).FirstOrDefault();
            if (summary is null)
            {
                return null;
            }

            // The HTML part is what a mail client shows, so it is the body Claude reads when there is one. The plain-text
            // alternative is fetched too, to compare: a text/plain part that says something else is a classic smuggling channel.
            var part = (BodyPartText?)summary.HtmlBody ?? summary.TextBody;
            string body = string.Empty;
            var isHtml = false;
            string? omitted = null;
            string? alternative = null;
            if (part is not null && BodyTooLarge(part.Octets) is { } reason)
            {
                omitted = reason;
            }
            else if (part is not null && await mailbox.GetBodyPartAsync(summary.UniqueId, part, ct) is TextPart text)
            {
                body = text.Text ?? string.Empty;
                isHtml = text.IsHtml;
                if (isHtml && summary.TextBody is { } plain && !ReferenceEquals(plain, part) && BodyTooLarge(plain.Octets) is null
                    && await mailbox.GetBodyPartAsync(summary.UniqueId, plain, ct) is TextPart plainText && !plainText.IsHtml)
                {
                    alternative = plainText.Text ?? string.Empty;
                }
            }

            var attachments = summary.Attachments
                .Select(a => new MailAttachmentInfo(a.FileName ?? a.ContentType?.Name ?? "(unnamed)", a.Octets > 0 ? (long)a.Octets : null))
                .ToList();
            var envelope = summary.Envelope;
            return new MailMessageView(
                summary.UniqueId.Id,
                envelope?.Date ?? summary.InternalDate,
                Addresses(envelope?.From),
                Addresses(envelope?.To),
                Addresses(envelope?.Cc),
                envelope?.Subject ?? string.Empty,
                summary.Flags?.HasFlag(MessageFlags.Seen) ?? false,
                body,
                isHtml,
                omitted,
                attachments,
                Sender(envelope),
                ReplyTo(envelope),
                alternative);
        }
        catch (Exception ex) when (Describe(ex, account: null, folder) is { } message)
        {
            throw new MailAccessException(message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (client.IsConnected)
            {
                using var quit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.DisconnectAsync(quit: true, quit.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ImapProtocolException or ImapCommandException or OperationCanceledException)
        {
            // Best effort: the connection is dropped anyway.
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>A safe, actionable message for the exceptions a mail call can raise; null for anything else (rethrown).</summary>
    internal static string? Describe(Exception ex, MailAccount? account, string? folder = null) => ex switch
    {
        AuthenticationException => account is null
            ? "The mail server refused the login."
            : $"The mail server refused the login for account '{account.Name}'. Check the username and password (for Gmail and others: an app password).",
        SslHandshakeException => "The TLS handshake with the mail server failed (untrusted certificate, or the wrong security mode: ssl vs starttls).",
        FolderNotFoundException => $"Folder '{folder}' does not exist. Use mail_folders to list the folders.",
        SocketException or ServiceNotConnectedException => account is null
            ? "The connection to the mail server was lost."
            : $"Could not connect to {account.Host}:{account.Port}.",
        TimeoutException => "The mail server did not answer in time.",
        ImapCommandException command => $"The mail server refused the command: {ServerText(command.Response + " " + command.ResponseText)}".TrimEnd(),
        ImapProtocolException or IOException => "The mail server connection failed.",
        NotSupportedException => "The mail server does not support a feature this request needs.",
        _ => null,
    };

    private async Task<IMailFolder> OpenReadOnlyAsync(string folder, CancellationToken ct)
    {
        var mailbox = string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase)
            ? client.Inbox
            : await client.GetFolderAsync(folder, ct);
        // EXAMINE: the mailbox state, \Seen included, cannot change through this connection.
        await mailbox.OpenAsync(FolderAccess.ReadOnly, ct);
        return mailbox;
    }

    /// <summary>Longest server-provided text quoted back in an error (it reaches Claude, so it is also cleaned).</summary>
    public const int MaxServerTextChars = 200;

    /// <summary>Server-provided text made inert: invisible and control characters removed, one line, capped.</summary>
    internal static string ServerText(string text) => MailText.Snippet(MailText.StripInvisible(text), MaxServerTextChars);

    /// <summary>The newest <paramref name="limit"/> UIDs, newest first. UIDs grow with arrival within a folder.</summary>
    internal static IReadOnlyList<uint> Newest(IEnumerable<uint> uids, int limit) =>
        limit <= 0 ? [] : uids.Distinct().OrderByDescending(u => u).Take(limit).ToList();

    /// <summary>Why a text part of <paramref name="octets"/> bytes is not downloaded, or null when it is small enough.</summary>
    internal static string? BodyTooLarge(long octets) =>
        octets > MaxBodyOctets ? $"the text is {octets / 1024} KB, too large to download" : null;

    internal static SearchQuery Query(MailSearchCriteria criteria)
    {
        SearchQuery query = SearchQuery.All;
        if (!string.IsNullOrEmpty(criteria.Text))
        {
            query = query.And(SearchQuery.MessageContains(criteria.Text));
        }

        if (!string.IsNullOrEmpty(criteria.From))
        {
            query = query.And(SearchQuery.FromContains(criteria.From));
        }

        if (criteria.Since is { } since)
        {
            query = query.And(SearchQuery.DeliveredAfter(since.ToDateTime(TimeOnly.MinValue)));
        }

        if (criteria.UnreadOnly)
        {
            query = query.And(SearchQuery.NotSeen);
        }

        return query;
    }

    private static MailSender? Sender(Envelope? envelope) =>
        envelope?.From.Mailboxes.FirstOrDefault() is { } from ? new MailSender(from.Name ?? string.Empty, from.Address ?? string.Empty) : null;

    private static List<string> ReplyTo(Envelope? envelope) =>
        envelope is null ? [] : [.. envelope.ReplyTo.Mailboxes.Select(m => m.Address ?? string.Empty).Where(a => a.Length > 0)];

    private static string Addresses(InternetAddressList? list) => list is null ? string.Empty : string.Join(", ", list.Select(a => a.ToString()));

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
