using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Email;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maiordomus.Application.Tests.Features.Auth;

public class EmailOutboxDispatcherTests
{
    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly RecordingSender _sender = new();

    private Task<int> Dispatch() =>
        new EmailOutboxDispatcher(_db.New(), _sender, _clock, NullLogger<EmailOutboxDispatcher>.Instance)
            .DispatchDueAsync(TestContext.Current.CancellationToken);

    private EmailOutboxMessage Message(string to = "ana@example.com") => new()
    {
        Id = Guid.NewGuid(),
        ToAddress = to,
        Subject = "Subject",
        TextBody = "Body 123456",
        HtmlBody = "<p>Body</p>",
        NextAttemptAt = _clock.GetUtcNow(),
        CreatedAt = _clock.GetUtcNow()
    };

    [Fact]
    public async Task Sends_due_messages_and_deletes_them()
    {
        await _db.AddAsync(Message());

        Assert.Equal(1, await Dispatch());

        Assert.Equal(new EmailMessage("ana@example.com", "Subject", "Body 123456", "<p>Body</p>"), Assert.Single(_sender.Sent));
        Assert.Empty(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Fact]
    public async Task A_failed_send_is_kept_and_retried_later_with_backoff()
    {
        await _db.AddAsync(Message());
        _sender.Fail = true;

        Assert.Equal(0, await Dispatch());

        var kept = Assert.Single(await _db.AllAsync<EmailOutboxMessage>());
        Assert.Equal(1, kept.Attempts);
        Assert.Equal(_clock.GetUtcNow().AddSeconds(10), kept.NextAttemptAt);
        Assert.Contains("InvalidOperationException", kept.LastError);

        // Not due yet: nothing is tried.
        _sender.Fail = false;
        Assert.Equal(0, await Dispatch());
        Assert.Empty(_sender.Sent);

        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, await Dispatch());
        Assert.Empty(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Fact]
    public async Task Gives_up_after_the_last_attempt()
    {
        var message = Message();
        message.Attempts = EmailOutboxDispatcher.MaxAttempts - 1;
        await _db.AddAsync(message);
        _sender.Fail = true;

        await Dispatch();

        Assert.Empty(await _db.AllAsync<EmailOutboxMessage>());
    }

    [Fact]
    public async Task Drops_messages_too_old_to_be_useful_without_sending_them()
    {
        await _db.AddAsync(Message());
        _clock.Advance(EmailOutboxDispatcher.MaxAge + TimeSpan.FromSeconds(1));

        Assert.Equal(0, await Dispatch());

        Assert.Empty(_sender.Sent);
        Assert.Empty(await _db.AllAsync<EmailOutboxMessage>());
    }

    private sealed class RecordingSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public bool Fail { get; set; }

        public Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            if (Fail)
            {
                throw new InvalidOperationException("smtp down");
            }

            Sent.Add(message);
            return Task.CompletedTask;
        }
    }
}
