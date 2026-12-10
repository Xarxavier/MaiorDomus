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
/// <remarks>
/// The user's switches arrive here: <see cref="WorkStateFrame"/> turns the terminal bridges on or off, and
/// <see cref="SleepFrame"/> stops them, cancels the running Claude turn and ends the session with
/// <see cref="SessionEnd.Asleep"/>, so the caller closes the connection and waits dormant.
/// </remarks>
/// <remarks>
/// A <see cref="CancelFrame"/> is handled beside the running prompt too: the running turn is stopped (the processor answers
/// it), a queued one is dropped and answered at once. Either way the id counts as answered, so a resend never runs it.
/// </remarks>
internal sealed class AgentSession(
    PromptProcessor processor,
    IBridgeCommands? bridge = null,
    IWorkspaceCommands? workspace = null,
    IWorkSwitch? workSwitch = null,
    Action<string>? log = null,
    TimeSpan? drainTimeout = null)
{
    /// <summary>How long a session put to sleep waits for its cancelled work before it ends anyway.</summary>
    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(15);

    private readonly RecentPrompts _recent = new();
    private readonly TimeSpan _drainTimeout = drainTimeout ?? DefaultDrainTimeout;

    public async Task<SessionEnd> RunAsync(IAgentDuplexConnection connection, HelloFrame hello, CancellationToken ct)
    {
        await connection.SendAsync(hello, ct);

        var work = Channel.CreateUnbounded<ServerFrame>(new UnboundedChannelOptions { SingleReader = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var prompts = new PromptTracker();
        var worker = RunWorkerAsync(work.Reader, connection, prompts, stop);
        var commands = new List<Task>();
        var asleep = false;
        if (bridge is not null)
        {
            await bridge.AttachAsync(connection, stop.Token);
        }

        try
        {
            while (!asleep && await connection.ReceiveAsync(stop.Token) is { } frame)
            {
                switch (frame)
                {
                    case PingFrame:
                        await connection.SendAsync(new PongFrame(), stop.Token);
                        break;
                    case WorkStateFrame state when workSwitch is not null:
                        await workSwitch.SetEnabledAsync(state.Enabled, stop.Token);
                        break;
                    case SleepFrame:
                        asleep = true;
                        // Stops the running Claude turn (its process is killed) and the queue; nothing is answered.
                        await stop.CancelAsync();
                        await StopBridgesQuietlyAsync(ct);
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
                    case CancelFrame cancel:
                        await CancelAsync(cancel.Id, prompts, connection, stop.Token);
                        break;
                    case PromptFrame prompt when !_recent.TryBegin(prompt.Id):
                        break;
                    case PromptFrame prompt:
                        prompts.Queued(prompt);
                        await work.Writer.WriteAsync(frame, stop.Token);
                        break;
                    case ResetFrame:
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
            // Asleep, the cancelled commands get a bounded wait: nothing may still answer once the caller closes the socket.
            await (asleep ? Task.WhenAll(commands).WaitAsync(_drainTimeout, ct) : Task.WhenAll(commands));
        }
        catch (TimeoutException)
        {
            log?.Invoke("A terminal command did not stop in time after sleep; dropping it.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A result that could not be sent: the server forgets the command after its timeout.
        }

        // Queued prompts still get processed; if the socket is gone their send fails, which ends the
        // session with an exception so the caller reconnects and the server re-delivers them.
        try
        {
            await (asleep ? worker.WaitAsync(_drainTimeout, ct) : worker);
        }
        catch (OperationCanceledException) when (asleep && !ct.IsCancellationRequested)
        {
            // The cancelled turn: the server cancelled that prompt for good, it is never answered.
        }
        catch (TimeoutException) when (asleep)
        {
            log?.Invoke("The Claude run did not stop in time after sleep; leaving it behind.");
        }
        finally
        {
            _recent.ForgetUnanswered();
        }

        return asleep ? SessionEnd.Asleep : SessionEnd.Closed;
    }

    /// <summary>Sleep must end the session whatever the bridges do: a failure to stop them is only logged.</summary>
    private async Task StopBridgesQuietlyAsync(CancellationToken ct)
    {
        if (workSwitch is null)
        {
            return;
        }

        try
        {
            await workSwitch.SetEnabledAsync(false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log?.Invoke($"Stopping the terminal bridges for sleep failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops a running turn (the processor sends its error) or drops a queued prompt and answers it here. A prompt no longer
    /// running or queued (unknown, answered, or finishing) is left alone.
    /// </summary>
    private async Task CancelAsync(string id, PromptTracker prompts, IAgentConnection connection, CancellationToken ct)
    {
        switch (prompts.Cancel(id))
        {
            case PromptTracker.Cancelled.Running running:
                try
                {
                    await running.Turn.CancelAsync();
                }
                catch (ObjectDisposedException)
                {
                    // The turn finished meanwhile and was answered as usual.
                }

                break;
            case PromptTracker.Cancelled.Dropped dropped:
                // It never ran, so the only taint is the server's own record of its session.
                var tainted = dropped.Prompt.SessionId is not null && dropped.Prompt.SessionTainted;
                await connection.SendAsync(new ErrorFrame(id, ErrorFrame.ClaudeCancelled, tainted), ct);
                _recent.Answered(id);
                break;
        }
    }

    private async Task RunWorkerAsync(ChannelReader<ServerFrame> reader, IAgentConnection connection, PromptTracker prompts, CancellationTokenSource stop)
    {
        try
        {
            await ProcessQueueAsync(reader, connection, prompts, stop.Token);
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
    }

    private async Task ProcessQueueAsync(ChannelReader<ServerFrame> reader, IAgentConnection connection, PromptTracker prompts, CancellationToken ct)
    {
        await foreach (var frame in reader.ReadAllAsync(ct))
        {
            switch (frame)
            {
                case ResetFrame reset:
                    processor.Reset(reset);
                    break;
                case PromptFrame prompt:
                    // Null when the prompt was cancelled while queued: it was answered already.
                    if (prompts.Start(prompt.Id) is not { } turn)
                    {
                        break;
                    }

                    bool handedBack;
                    try
                    {
                        // A prompt handed back for a missing session is forgotten before the server can resend it.
                        handedBack = await processor.ProcessAsync(prompt, connection, ct, turn.Token, () => _recent.Forget(prompt.Id));
                    }
                    finally
                    {
                        prompts.Finished(prompt.Id);
                        turn.Dispose();
                    }

                    if (!handedBack)
                    {
                        _recent.Answered(prompt.Id);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The prompts of one connection that are queued or running, so a cancel finds them: a queued prompt is taken out of
    /// the queue, a running one is given its stop signal. Starting and cancelling are atomic with each other, so a prompt is
    /// either dropped before it runs or stopped while it runs, never neither.
    /// </summary>
    private sealed class PromptTracker
    {
        private readonly Dictionary<string, PromptFrame> _queued = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public void Queued(PromptFrame prompt)
        {
            lock (_gate)
            {
                _queued[prompt.Id] = prompt;
            }
        }

        /// <summary>The turn's stop signal, or null when the prompt was cancelled while queued.</summary>
        public CancellationTokenSource? Start(string id)
        {
            lock (_gate)
            {
                if (!_queued.Remove(id))
                {
                    return null;
                }

                var turn = new CancellationTokenSource();
                _running[id] = turn;
                return turn;
            }
        }

        public void Finished(string id)
        {
            lock (_gate)
            {
                _running.Remove(id);
            }
        }

        public Cancelled? Cancel(string id)
        {
            lock (_gate)
            {
                if (_queued.Remove(id, out var prompt))
                {
                    return new Cancelled.Dropped(prompt);
                }

                return _running.TryGetValue(id, out var turn) ? new Cancelled.Running(turn) : null;
            }
        }

        public abstract record Cancelled
        {
            public sealed record Dropped(PromptFrame Prompt) : Cancelled;

            public sealed record Running(CancellationTokenSource Turn) : Cancelled;
        }
    }
}

internal enum SessionEnd
{
    /// <summary>The connection ended (closed by the server or broken): reconnect.</summary>
    Closed,

    /// <summary>The server put the assistant to sleep: stay disconnected and poll until awake.</summary>
    Asleep,
}
