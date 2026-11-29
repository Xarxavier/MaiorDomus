using System.Threading.Channels;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Application;

/// <summary>
/// Serves one live connection: hello first, then a receive loop that answers pings immediately
/// while prompts run one at a time on a separate worker. Keeping pings off the prompt path matters
/// because a Claude turn can take minutes and the server would otherwise think the agent is dead.
/// </summary>
/// <remarks>
/// Terminal commands (<see cref="BridgeCommandFrame"/>) run off the prompt queue too: typing into a
/// terminal tab must not wait for an assistant turn to finish.
/// </remarks>
/// <remarks>
/// A prompt id already running, queued or answered is ignored: the server may send a prompt again
/// after a reconnect race, and running it twice would answer the chat twice.
/// </remarks>
internal sealed class AgentSession(PromptProcessor processor, IBridgeCommands? bridge = null, IWorkspaceCommands? workspace = null)
{
    private readonly RecentPrompts _recent = new();

    public async Task RunAsync(IAgentDuplexConnection connection, HelloFrame hello, CancellationToken ct)
    {
        await connection.SendAsync(hello, ct);

        var work = Channel.CreateUnbounded<ServerFrame>(new UnboundedChannelOptions { SingleReader = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var worker = RunWorkerAsync(work.Reader, connection, stop);
        var commands = new List<Task>();
        if (bridge is not null)
        {
            await bridge.AttachAsync(connection, stop.Token);
        }

        try
        {
            while (await connection.ReceiveAsync(stop.Token) is { } frame)
            {
                switch (frame)
                {
                    case PingFrame:
                        await connection.SendAsync(new PongFrame(), stop.Token);
                        break;
                    case BridgeCommandFrame command:
                        commands.RemoveAll(t => t.IsCompleted);
                        commands.Add(bridge is null
                            ? connection.SendAsync(new BridgeResultFrame(command.Id, false, "bridge_unavailable"), stop.Token)
                            : bridge.HandleAsync(command, connection, stop.Token));
                        break;
                    case WorkspaceCommandFrame clone:
                        // A clone can take minutes: like terminal commands it runs beside the prompt queue.
                        commands.RemoveAll(t => t.IsCompleted);
                        commands.Add(workspace is null
                            ? connection.SendAsync(new BridgeResultFrame(clone.Id, false, "internal"), stop.Token)
                            : workspace.HandleAsync(clone, connection, stop.Token));
                        break;
                    case PromptFrame prompt when !_recent.TryBegin(prompt.Id):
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
            bridge?.Detach(connection);
        }

        try
        {
            await Task.WhenAll(commands);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A result that could not be sent: the server forgets the command after its timeout.
        }

        // Queued prompts still get processed; if the socket is gone their send fails, which ends the
        // session with an exception so the caller reconnects and the server re-delivers them.
        try
        {
            await worker;
        }
        finally
        {
            _recent.ForgetUnanswered();
        }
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
                    _recent.Answered(prompt.Id);
                    break;
            }
        }
    }
}
