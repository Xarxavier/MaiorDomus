using System.Net.Sockets;
using Telegram.Bot.Exceptions;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// How a failed Bot API call is treated: flood control (with Telegram's <c>retry_after</c>), a timeout, a transient
/// failure worth repeating (network, Telegram's 5xx), or a refusal that repeating would not change.
/// </summary>
public static class TelegramFailures
{
    /// <summary>Telegram's <c>retry_after</c> when <paramref name="ex"/> is flood control (429), else null.</summary>
    public static TimeSpan? RetryAfterOf(Exception ex) => ex switch
    {
        TelegramRateLimitedException limited => Clamp(limited.RetryAfter),
        ApiRequestException { ErrorCode: 429 } api => Clamp(TimeSpan.FromSeconds(api.Parameters?.RetryAfter ?? 1)),
        _ => null,
    };

    /// <summary>
    /// The call timed out: a cancellation while the caller's <paramref name="ct"/> is not cancelled, or the Bot API
    /// client's own "request timed out". The request may still have reached Telegram.
    /// </summary>
    public static bool IsTimeout(Exception ex, CancellationToken ct) => ex switch
    {
        OperationCanceledException => !ct.IsCancellationRequested,
        ApiRequestException => false,
        RequestException { InnerException: OperationCanceledException or TimeoutException } => true,
        _ => false,
    };

    /// <summary>
    /// The request did not get through for a reason that may pass: the network failed before an answer, or Telegram
    /// answered 5xx. Timeouts and flood control are told apart by <see cref="IsTimeout"/> and <see cref="RetryAfterOf"/>.
    /// </summary>
    public static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        _ when IsTimeout(ex, ct) => false,
        ApiRequestException api => api.ErrorCode >= 500,
        RequestException or HttpRequestException => true,
        _ => false,
    };

    /// <summary>
    /// The request provably never reached Telegram, so sending it again cannot duplicate it: the name did not resolve,
    /// the connection (or its TLS handshake) could not be established, or the connection attempt timed out. A failure
    /// after the request may have been written (a reset, a read timeout, a 5xx) does not count: it is ambiguous.
    /// </summary>
    public static bool NeverReachedTelegram(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case ApiRequestException:
                    // Telegram answered: whatever the code, the request reached it.
                    return false;
                case HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError }:
                    return true;
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData
                    or SocketError.ConnectionRefused or SocketError.HostUnreachable or SocketError.NetworkUnreachable }:
                    // A connect timeout arrives as ConnectionError above; a bare socket TimedOut could be a read, so it is not here.
                    return true;
            }
        }

        return false;
    }

    /// <summary>Telegram answered with a refusal (4xx other than 429): sending the same request again changes nothing.</summary>
    public static bool IsRefusal(Exception ex) => ex is ApiRequestException { ErrorCode: >= 400 and < 500 and not 429 };

    private static TimeSpan Clamp(TimeSpan wait) => wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
}
