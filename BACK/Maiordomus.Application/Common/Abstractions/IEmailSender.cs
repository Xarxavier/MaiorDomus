namespace Maiordomus.Application.Common.Abstractions;

/// <summary>Port to whatever delivers email (SMTP in production). Called only by the outbox worker.</summary>
public interface IEmailSender
{
    Task SendAsync(EmailMessage message, CancellationToken ct);
}

public sealed record EmailMessage(string To, string Subject, string TextBody, string? HtmlBody);
