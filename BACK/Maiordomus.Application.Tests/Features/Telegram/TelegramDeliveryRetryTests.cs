using System.Net.Sockets;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// A reply or notice is sent again only when Telegram provably never got it (no connection) or asked to wait (429), a
/// bounded number of times and within a deadline; anything that may have arrived is never repeated.
/// </summary>
public class TelegramDeliveryRetryTests
{
    private readonly TelegramUpdateHandlerTests.FakeTelegramApi _telegram = new();
    private readonly FakeTimeProvider _time = new(TestClock.DefaultStart);
    private readonly TelegramHealth _health;

    public TelegramDeliveryRetryTests()
    {
        _health = new TelegramHealth(_time, NullLogger<TelegramHealth>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Guid Ana = Guid.NewGuid();
    private readonly TestDb _db = new();

    private TelegramChatChannel Channel() => new(_telegram, NullLogger<TelegramChatChannel>.Instance, time: _time, health: _health);

    private TelegramChatChannel TopicChannel()
    {
        var topics = new TelegramTopics(_telegram, new TelegramUpdateHandlerTests.FakeBotInfo(), TelegramUpdateHandlerTests.Scopes(_db, _time), _time,
            NullLogger<TelegramTopics>.Instance);
        return new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance, topics, time: _time, health: _health);
    }

    private static ApiRequestException Api(int code, int? retryAfter = null) =>
        new("Bot API error", code, retryAfter is { } seconds ? new ResponseParameters { RetryAfter = seconds } : null);

    /// <summary>Telegram.Bot wraps a failed connection like this: the request never left.</summary>
    private static RequestException Refused() =>
        new("Request failed", new HttpRequestException(HttpRequestError.ConnectionError, "connection refused", new SocketException((int)SocketError.ConnectionRefused)));

    private static RequestException NoDns() =>
        new("Request failed", new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"));

    /// <summary>Waits (real time, bounded) until the fake saw <paramref name="attempts"/> sends.</summary>
    private async Task AttemptsAsync(int attempts)
    {
        for (var i = 0; i < 250 && _telegram.SendAttempts < attempts; i++)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Equal(attempts, _telegram.SendAttempts);
        // Let the retry reach its delay before the clock moves.
        await Task.Delay(50, Ct);
    }

    [Fact]
    public async Task A_refused_connection_is_retried_after_the_backoff_and_delivered_once()
    {
        _telegram.SendFailures.Enqueue(Refused());

        var send = Channel().DeliverAsync("100", "the reply", Ct);
        await AttemptsAsync(1);
        _time.Advance(TelegramChatChannel.RetryBackoff);

        Assert.Equal(ChatDelivery.Delivered, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal([(100L, "the reply")], _telegram.Sent);
        Assert.Equal(2, _telegram.SendAttempts);
    }

    [Fact]
    public async Task A_name_that_does_not_resolve_is_retried()
    {
        _telegram.SendFailures.Enqueue(NoDns());

        var send = Channel().DeliverAsync("100", "the reply", Ct);
        await AttemptsAsync(1);
        _time.Advance(TelegramChatChannel.RetryBackoff);

        Assert.Equal(ChatDelivery.Delivered, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    public static TheoryData<Exception> MayHaveArrived => new()
    {
        Api(500),
        Api(502),
        Api(504),
        new RequestException("Request failed", new HttpRequestException(HttpRequestError.ResponseEnded, "connection reset")),
        new HttpRequestException("connection reset"),
        new TaskCanceledException("timed out", new TimeoutException()),
        new RequestException("Request timed out", new TaskCanceledException()),
    };

    [Theory]
    [MemberData(nameof(MayHaveArrived))]
    public async Task A_failure_after_the_request_may_have_arrived_is_never_repeated(Exception failure)
    {
        _telegram.SendFailures.Enqueue(failure);

        Assert.Equal(ChatDelivery.Failed, await Channel().DeliverAsync("100", "the reply", Ct));
        Assert.Equal(1, _telegram.SendAttempts);
    }

    [Fact]
    public async Task A_refusal_is_not_repeated()
    {
        _telegram.SendFailures.Enqueue(Api(403));

        Assert.Equal(ChatDelivery.Failed, await Channel().DeliverAsync("100", "the reply", Ct));
        Assert.Equal(1, _telegram.SendAttempts);
    }

    [Fact]
    public async Task Flood_control_waits_for_retry_after_before_sending_again()
    {
        _telegram.SendFailures.Enqueue(Api(429, retryAfter: 3));

        var send = Channel().DeliverAsync("100", "the reply", Ct);
        await AttemptsAsync(1);
        _time.Advance(TimeSpan.FromSeconds(2.9));
        await Task.Delay(100, Ct);
        Assert.Equal(1, _telegram.SendAttempts);
        _time.Advance(TimeSpan.FromSeconds(0.1));

        Assert.Equal(ChatDelivery.Delivered, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(2, _telegram.SendAttempts);
        Assert.Single(_telegram.Sent);
    }

    [Fact]
    public async Task Flood_control_outlasting_the_deadline_is_not_sent_and_blocks_other_senders()
    {
        _telegram.SendFailures.Enqueue(new TelegramRateLimitedException(TelegramChatChannel.DeliveryDeadline));

        Assert.Equal(ChatDelivery.NotSent, await Channel().DeliverAsync("100", "the reply", Ct));
        Assert.Equal(TelegramChatChannel.DeliveryDeadline, _health.Remaining);

        // Another chat's notice does not even try while flood control holds.
        Assert.Equal(ChatDelivery.NotSent, await Channel().DeliverAsync("200", "a notice", Ct));
        Assert.Equal(1, _telegram.SendAttempts);
    }

    [Fact]
    public async Task A_short_shared_flood_control_is_waited_out_before_the_first_attempt()
    {
        _health.Block(TimeSpan.FromSeconds(2));

        var send = Channel().DeliverAsync("100", "the reply", Ct);
        await Task.Delay(100, Ct);
        Assert.Equal(0, _telegram.SendAttempts);
        _time.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(ChatDelivery.Delivered, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task Retries_are_bounded_and_report_not_sent()
    {
        for (var i = 0; i < 10; i++)
        {
            _telegram.SendFailures.Enqueue(Refused());
        }

        var send = Channel().DeliverAsync("100", "the reply", Ct);
        await AttemptsAsync(1);
        _time.Advance(TelegramChatChannel.RetryBackoff);
        await AttemptsAsync(2);
        _time.Advance(TelegramChatChannel.RetryBackoff * 2);

        Assert.Equal(ChatDelivery.NotSent, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(TelegramChatChannel.DeliveryAttempts, _telegram.SendAttempts);
        Assert.Empty(_telegram.Sent);
    }

    [Fact]
    public async Task A_request_still_running_at_the_deadline_is_aborted_and_counts_as_failed()
    {
        var hold = new TaskCompletionSource();
        _telegram.SendGate = hold;

        var send = Channel().DeliverAsync("100", "the reply", Ct);
        await AttemptsAsync(1);
        _time.Advance(TelegramChatChannel.DeliveryDeadline);

        Assert.Equal(ChatDelivery.Failed, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(1, _telegram.SendAttempts);
    }

    [Fact]
    public async Task Only_the_first_part_of_a_long_reply_may_be_sent_again_later()
    {
        var text = new string('x', TelegramText.MaxLength) + "tail";

        // Nothing arrived: the caller may send the whole text again later.
        _telegram.SendFailures.Enqueue(Api(429, retryAfter: 60));
        Assert.Equal(ChatDelivery.NotSent, await Channel().DeliverAsync("100", text, Ct));

        // The first part arrived, the second did not: sending it all again would repeat the first.
        _time.Advance(TimeSpan.FromSeconds(60));
        _telegram.SendFailures.Enqueue(null);
        _telegram.SendFailures.Enqueue(Api(429, retryAfter: 60));
        Assert.Equal(ChatDelivery.Failed, await Channel().DeliverAsync("100", text, Ct));
        Assert.Equal([new string('x', TelegramText.MaxLength)], _telegram.Sent.Select(s => s.Text));
    }

    [Fact]
    public async Task Cancellation_while_waiting_after_a_refused_connection_is_not_sent()
    {
        _telegram.SendFailures.Enqueue(Refused());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var send = Channel().DeliverAsync("100", "the reply", cts.Token);
        await AttemptsAsync(1);
        await cts.CancelAsync();

        Assert.Equal(ChatDelivery.NotSent, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(1, _telegram.SendAttempts);
    }

    [Fact]
    public async Task Cancellation_before_any_request_is_not_sent()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await cts.CancelAsync();

        Assert.Equal(ChatDelivery.NotSent, await Channel().DeliverAsync("100", "the reply", cts.Token));
        Assert.Equal(0, _telegram.SendAttempts);
    }

    [Fact]
    public async Task Cancellation_during_a_request_may_have_delivered_it_so_it_failed()
    {
        _telegram.SendGate = new TaskCompletionSource();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var send = Channel().DeliverAsync("100", "the reply", cts.Token);
        await AttemptsAsync(1);
        await cts.CancelAsync();

        Assert.Equal(ChatDelivery.Failed, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task A_failure_while_finding_the_topic_sent_nothing()
    {
        var channel = TopicChannel();
        _telegram.TopicsEnabled = true;
        _telegram.TopicsEnabledFailures.Enqueue(new InvalidOperationException("database unavailable"));

        Assert.Equal(ChatDelivery.NotSent, await channel.DeliverAsync("100", "the reply", Ct));
        Assert.Equal(0, _telegram.SendAttempts);
    }

    [Fact]
    public async Task The_deadline_running_out_while_finding_the_topic_sent_nothing()
    {
        var channel = TopicChannel();
        _telegram.TopicsEnabled = true;
        _telegram.TopicsEnabledGate = new TaskCompletionSource();

        var send = channel.DeliverAsync("100", "the reply", Ct);
        await Task.Delay(50, Ct);
        _time.Advance(TelegramChatChannel.DeliveryDeadline);

        Assert.Equal(ChatDelivery.NotSent, await send.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.Equal(0, _telegram.SendAttempts);
    }

    [Fact]
    public async Task In_topic_mode_a_gone_topic_is_made_again_and_the_reply_sent_once()
    {
        var channel = TopicChannel();
        _telegram.TopicsEnabled = true;
        await _db.AddAsync(new TelegramLink { UserId = Ana, ChatId = 100, LinkedAt = TestClock.DefaultStart });
        Assert.Equal(ChatDelivery.Delivered, await channel.DeliverAsync("100", "first", Ct));
        var topic = Assert.Single(_telegram.CreatedTopics).ThreadId;
        _telegram.GoneTopics.Add(topic);

        Assert.Equal(ChatDelivery.Delivered, await channel.DeliverAsync("100", "second", Ct));

        Assert.Equal(["first", "second"], _telegram.Sent.Select(s => s.Text));
        Assert.Equal(2, _telegram.CreatedTopics.Count);
    }

    [Fact]
    public async Task Send_reports_only_a_delivered_text_as_sent()
    {
        _telegram.SendFailures.Enqueue(Api(403));

        Assert.False(await Channel().SendAsync("100", "refused", Ct));
        Assert.True(await Channel().SendAsync("100", "fine", Ct));
    }
}
