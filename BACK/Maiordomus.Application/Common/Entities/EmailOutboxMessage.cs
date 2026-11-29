namespace Maiordomus.Application.Common.Entities;

/// <summary>
/// An email waiting to be sent. Handlers write it in the same transaction as the data it is about,
/// and a background worker delivers it, so request latency never depends on (or reveals anything
/// through) the mail server. Rows are deleted once sent or abandoned: bodies may hold sign-in codes.
/// </summary>
public class EmailOutboxMessage
{
    public Guid Id { get; set; }
    public string ToAddress { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string TextBody { get; set; } = string.Empty;
    public string? HtmlBody { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
