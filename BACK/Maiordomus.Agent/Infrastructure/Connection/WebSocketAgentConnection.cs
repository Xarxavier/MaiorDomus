using System.Net;
using System.Net.WebSockets;
using System.Text;
using Maiordomus.Agent.Application;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Infrastructure.Connection;

internal sealed class AgentConnectionRejectedException(HttpStatusCode status)
    : Exception($"The server rejected the agent connection ({(int)status}). Check the token.")
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>The server refused the connection because the user's assistant is asleep (409 with the asleep state header).</summary>
internal sealed class AgentAsleepException() : Exception("The assistant is asleep.");

/// <summary>Outbound WebSocket to <c>/api/agent/ws</c> authenticated with the personal access token.</summary>
internal sealed class WebSocketAgentConnection : IAgentDuplexConnection
{
    // Prompts are chat messages; anything larger is not a legitimate frame.
    private const int MaxFrameBytes = 1024 * 1024;

    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Action<string>? _log;

    private WebSocketAgentConnection(ClientWebSocket socket, Action<string>? log)
    {
        _socket = socket;
        _log = log;
    }

    /// <summary>Upgrade header with the machine name, so the server knows which connection this one replaces before any frame.</summary>
    public const string MachineHeader = "X-Maiordomus-Machine";

    /// <summary>
    /// Upgrade header with this agent's capabilities, comma-separated (the same as <c>hello</c>), so the server already uses
    /// them for the prompt it sends on connect, before the hello arrives.
    /// </summary>
    public const string CapabilitiesHeader = "X-Maiordomus-Capabilities";

    /// <summary>Response header of an upgrade refused while asleep, with the value <see cref="AsleepState"/>.</summary>
    public const string StateHeader = "X-Maiordomus-Agent-State";
    public const string AsleepState = "asleep";

    public static async Task<WebSocketAgentConnection> ConnectAsync(
        Uri uri, string token, string machine, IReadOnlyList<string> capabilities, Action<string>? log, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        socket.Options.SetRequestHeader(MachineHeader, machine);
        socket.Options.SetRequestHeader(CapabilitiesHeader, string.Join(',', capabilities));
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await socket.ConnectAsync(uri, ct);
        }
        catch (WebSocketException) when (IsAsleepRefusal(socket.HttpStatusCode, socket.HttpResponseHeaders))
        {
            socket.Dispose();
            throw new AgentAsleepException();
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            throw new AgentConnectionRejectedException(status);
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        return new WebSocketAgentConnection(socket, log);
    }

    public static bool IsAsleepRefusal(HttpStatusCode status, IReadOnlyDictionary<string, IEnumerable<string>>? headers) =>
        status == HttpStatusCode.Conflict
        && headers is not null
        && headers.Any(h => string.Equals(h.Key, StateHeader, StringComparison.OrdinalIgnoreCase)
            && h.Value.Any(v => string.Equals(v, AsleepState, StringComparison.OrdinalIgnoreCase)));

    public async Task SendAsync(AgentFrame frame, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(FrameSerializer.Serialize(frame));
        await _sendLock.WaitAsync(ct);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<ServerFrame?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await _socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxFrameBytes)
                {
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Frame too large", ct);
                    return null;
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            var frame = FrameSerializer.Deserialize(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            if (frame is not null)
            {
                return frame;
            }

            _log?.Invoke("Ignored an unknown or malformed frame from the server.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Agent stopping", timeout.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
            {
                // Closing is best effort; the server handles abrupt disconnects too.
            }
        }

        _socket.Dispose();
        _sendLock.Dispose();
    }
}
