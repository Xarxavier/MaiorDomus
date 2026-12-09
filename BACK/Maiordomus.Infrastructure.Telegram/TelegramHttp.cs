using System.Net;
using System.Net.Sockets;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// The HTTP client behind the bot. A connection that cannot be made within <see cref="ConnectTimeout"/> (a route silently
/// dropping packets included) fails as a connection error (<see cref="HttpRequestError.ConnectionError"/>), which
/// <see cref="TelegramFailures.NeverReachedTelegram"/> recognizes: nothing was sent, so a reply can safely go out again
/// later. Left to the overall timeout instead, it would look like any timeout, which may come after Telegram took the
/// message. Every request is bounded by <see cref="RequestTimeout"/>, longer than the update long poll.
/// </summary>
public static class TelegramHttp
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The long poll (<see cref="TelegramPollingService.LongPoll"/>) plus a margin for Telegram to answer it.</summary>
    public static readonly TimeSpan RequestTimeout = TelegramPollingService.LongPoll + TimeSpan.FromSeconds(30);

    /// <summary>Opens a TCP connection to an endpoint; a parameter only so tests can stand in for the network.</summary>
    public delegate ValueTask ConnectSocket(Socket socket, EndPoint endpoint, CancellationToken ct);

    public static HttpClient CreateClient() => new(CreateHandler()) { Timeout = RequestTimeout };

    public static SocketsHttpHandler CreateHandler(TimeSpan? connectTimeout = null, ConnectSocket? connect = null)
    {
        var timeout = connectTimeout ?? ConnectTimeout;
        var open = connect ?? ((socket, endpoint, ct) => socket.ConnectAsync(endpoint, ct));
        return new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bounded.CancelAfter(timeout);
                try
                {
                    await open(socket, context.DnsEndPoint, bounded.Token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Surfaces as HttpRequestException(ConnectionError): the request was never written.
                    socket.Dispose();
                    throw new SocketException((int)SocketError.TimedOut);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
    }
}
