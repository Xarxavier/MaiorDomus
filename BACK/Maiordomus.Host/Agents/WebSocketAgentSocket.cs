using System.Net.WebSockets;
using System.Text;

namespace Maiordomus.Host.Agents;

/// <summary>The hub's view of an accepted agent WebSocket, plus the receive loop that feeds it frames.</summary>
public sealed class WebSocketAgentSocket(WebSocket socket) : IAgentSocket, IDisposable
{
    /// <summary>Replies are chat messages; anything larger is not a legitimate frame (same cap as the agent).</summary>
    public const int MaxFrameBytes = 1024 * 1024;

    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public async Task SendAsync(string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct);
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task CloseAsync(AgentCloseStatus status, string reason, CancellationToken ct)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            var closeStatus = status == AgentCloseStatus.Normal ? WebSocketCloseStatus.NormalClosure : WebSocketCloseStatus.PolicyViolation;
            await socket.CloseOutputAsync(closeStatus, reason, ct);
        }
    }

    /// <summary>Yields text frames until the peer closes or sends an oversized frame. Binary frames are skipped.</summary>
    public async IAsyncEnumerable<string> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    yield break;
                }

                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxFrameBytes)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Frame too large", ct);
                    yield break;
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                yield return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            }
        }
    }

    public void Dispose() => _sendLock.Dispose();
}
