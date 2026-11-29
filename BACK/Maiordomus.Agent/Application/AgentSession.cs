using System.Threading.Channels;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Application;

/// <summary>
/// Serves one live connection: hello first, then a receive loop that answers pings immediately
/// while prompts run one at a time on a separate worker. Keeping pings off the prompt path matters
/// because a Claude turn can take minutes and the server would otherwise think the agent is dead.
/// </summary>
internal sealed class AgentSession(PromptProcessor processor)
{
    public async Task RunAsync(IAgentDuplexConnection connection, HelloFrame hello, CancellationToken ct)
    {
        await connection.SendAsync(hello, ct);

        var work = Channel.CreateUnbounded<ServerFrame>(new UnboundedChannelOptions { SingleReader = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var worker = RunWorkerAsync(work.Reader, connection, stop);

        try
        {
            while (await connection.ReceiveAsync(stop.Token) is { } frame)
            {
                switch (frame)
                {
                    case PingFrame:
                        await connection.SendAsync(new PongFrame(), stop.Token);
                        break;
                    case PromptFrame or ResetFrame:
                        // Resets go through the same queue so they apply in order relative to prompts.
                        await work.Writer.WriteAsync(frame, stop.Token);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The worker failed and cancelled the receive loop; its exception is rethrown below.
        }
        finally
        {
            work.Writer.TryComplete();
        }

        // Queued prompts still get processed; if the socket is gone their send fails, which ends the
        // session with an exception so the caller reconnects and the server re-delivers them.
        await worker;
    }

    private async Task RunWorkerAsync(ChannelReader<ServerFrame> reader, IAgentConnection connection, CancellationTokenSource stop)
    {
        try
        {
            await ProcessQueueAsync(reader, connection, stop.Token);
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
    }

    private async Task ProcessQueueAsync(ChannelReader<ServerFrame> reader, IAgentConnection connection, CancellationToken ct)
    {
        await foreach (var frame in reader.ReadAllAsync(ct))
        {
            switch (frame)
            {
                case ResetFrame reset:
                    processor.Reset(reset);
                    break;
                case PromptFrame prompt:
                    await processor.ProcessAsync(prompt, connection, ct);
                    break;
            }
        }
    }
}
