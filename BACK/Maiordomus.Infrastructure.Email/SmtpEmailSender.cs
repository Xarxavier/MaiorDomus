using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Security;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace Maiordomus.Infrastructure.Email;

/// <summary>
/// Sends through an SMTP server. TLS is mandatory (implicit on 465, STARTTLS elsewhere): an opportunistic
/// mode would let a network attacker strip it and read sign-in codes.
/// </summary>
public sealed class SmtpEmailSender(SmtpOptions options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    private const int TimeoutMilliseconds = 30_000;

    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        var host = options.Host ?? throw new InvalidOperationException("SMTP_HOST is required to send email.");
        var mime = BuildMessage(options.From, message);
        var security = options.Port == SmtpOptions.ImplicitTlsPort
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;

        using var client = new SmtpClient { Timeout = TimeoutMilliseconds };
        await client.ConnectAsync(host, options.Port, security, ct);
        if (!string.IsNullOrEmpty(options.User))
        {
            await client.AuthenticateAsync(options.User, options.Password ?? string.Empty, ct);
        }

        await client.SendAsync(mime, ct);
        await client.DisconnectAsync(quit: true, ct);

        logger.LogInformation("Sent email '{Subject}' to {Recipient}.", message.Subject, EmailMasking.Mask(message.To));
    }

    internal static MimeMessage BuildMessage(string from, EmailMessage message)
    {
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(from));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new BodyBuilder { TextBody = message.TextBody, HtmlBody = message.HtmlBody }.ToMessageBody();
        return mime;
    }
}
