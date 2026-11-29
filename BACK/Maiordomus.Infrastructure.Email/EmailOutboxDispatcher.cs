using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Email;

/// <summary>
/// Delivers due rows of the email outbox. A sent row is deleted at once and so is one that cannot be
/// delivered in time: bodies can hold sign-in codes, so nothing is kept longer than it is useful.
/// Each row is saved on its own, so a crash mid-batch never re-sends what already went out.
/// Assumes one server process, which is how Maiordomus is deployed.
/// </summary>
public sealed class EmailOutboxDispatcher(
    IMaiordomusDb db,
    IEmailSender sender,
    TimeProvider time,
    ILogger<EmailOutboxDispatcher> logger)
{
    public const int BatchSize = 20;
    public const int MaxAttempts = 5;
    private const int MaxErrorLength = 500;

    /// <summary>Past this age a sign-in code has expired anyway; sending it would only confuse.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);

    /// <summary>Sends every due message (up to one batch) and returns how many were sent.</summary>
    public async Task<int> DispatchDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var due = await db.Set<EmailOutboxMessage>()
            .AsTracking()
            .Where(m => m.NextAttemptAt <= now)
            .OrderBy(m => m.CreatedAt)
            .Take(BatchSize)
            .ToListAsync(ct);

        var sent = 0;
        foreach (var message in due)
        {
            if (now - message.CreatedAt > MaxAge)
            {
                logger.LogWarning("Dropped an email to {Recipient}: it could not be sent in time.", EmailMasking.Mask(message.ToAddress));
                db.Set<EmailOutboxMessage>().Remove(message);
            }
            else if (await TrySendAsync(message, ct))
            {
                db.Set<EmailOutboxMessage>().Remove(message);
                sent++;
            }
            else if (message.Attempts >= MaxAttempts)
            {
                logger.LogError("Gave up on an email to {Recipient} after {Attempts} attempts.", EmailMasking.Mask(message.ToAddress), message.Attempts);
                db.Set<EmailOutboxMessage>().Remove(message);
            }

            await db.SaveChangesAsync(ct);
        }

        return sent;
    }

    private async Task<bool> TrySendAsync(EmailOutboxMessage message, CancellationToken ct)
    {
        try
        {
            await sender.SendAsync(new EmailMessage(message.ToAddress, message.Subject, message.TextBody, message.HtmlBody), ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            message.Attempts++;
            // Exponential backoff (10 s, 20 s, 40 s, ...) so a mail server outage is not hammered.
            message.NextAttemptAt = time.GetUtcNow().AddSeconds(10 * Math.Pow(2, message.Attempts - 1));
            var error = $"{ex.GetType().Name}: {ex.Message}";
            message.LastError = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
            logger.LogWarning(ex, "Could not send an email to {Recipient} (attempt {Attempt}).", EmailMasking.Mask(message.ToAddress), message.Attempts);
            return false;
        }
    }
}
