using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Security;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Email;

/// <summary>
/// Used when no SMTP server is configured: nothing is sent, the email is logged instead. The body (which
/// holds the sign-in code) is logged only when <paramref name="logBody"/> is set, which happens in
/// Development so a developer can sign in without a mail server; elsewhere only the masked recipient is.
/// </summary>
public sealed class LogEmailSender(ILogger<LogEmailSender> logger, bool logBody) : IEmailSender
{
    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        if (logBody)
        {
            logger.LogWarning(
                "SMTP is not configured; email '{Subject}' to {Recipient} was not sent. Body:{NewLine}{Body}",
                message.Subject, message.To, Environment.NewLine, message.TextBody);
        }
        else
        {
            logger.LogWarning(
                "SMTP is not configured; email '{Subject}' to {Recipient} was not sent.",
                message.Subject, EmailMasking.Mask(message.To));
        }

        return Task.CompletedTask;
    }
}
