using Maiordomus.Infrastructure.Telegram;
using Telegram.Bot.Exceptions;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>
/// The bot's HTTP client turns a connection that cannot be made in time (a route silently dropping packets) into a
/// connection error, so a reply that never left is recognized as never sent and goes out again later.
/// </summary>
public class TelegramHttpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_connect_that_never_completes_fails_as_a_connection_error_that_never_reached_telegram()
    {
        // Stands in for the network: the connection attempt hangs, as when packets are silently dropped.
        using var http = new HttpClient(TelegramHttp.CreateHandler(TimeSpan.FromMilliseconds(100), (_, _, ct) => new ValueTask(Task.Delay(Timeout.Infinite, ct))));

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://telegram.invalid/", Ct));

        Assert.Equal(HttpRequestError.ConnectionError, failure.HttpRequestError);
        Assert.True(TelegramFailures.NeverReachedTelegram(failure));
        // As the Bot API client reports it.
        Assert.True(TelegramFailures.NeverReachedTelegram(new RequestException("Bot API Service Failure", failure)));
    }

    [Fact]
    public void A_request_timing_out_after_the_connection_was_made_is_not_never_sent()
    {
        var timedOut = new RequestException("Bot API Request timed out", new TaskCanceledException("canceled", new TimeoutException("HttpClient.Timeout")));

        Assert.False(TelegramFailures.NeverReachedTelegram(timedOut));
    }

    [Fact]
    public void The_client_connects_within_seconds_and_outlasts_the_long_poll()
    {
        using var client = TelegramHttp.CreateClient();

        Assert.Equal(TimeSpan.FromSeconds(3), TelegramHttp.ConnectTimeout);
        Assert.True(client.Timeout > TelegramPollingService.LongPoll, "a long poll would be cut off");
        Assert.True(client.Timeout <= TimeSpan.FromMinutes(1));
    }
}
