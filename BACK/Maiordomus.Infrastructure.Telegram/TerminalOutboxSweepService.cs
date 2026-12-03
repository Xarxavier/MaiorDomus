using Maiordomus.Application.Features.Terminal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Runs the delivery outbox's sweep (<see cref="TerminalOutbox.SweepAsync"/>) every <see cref="Interval"/>: retries texts
/// whose backoff is over and expires those older than 24 hours. Events (reconnects, tab updates, finished turns) deliver
/// sooner; the sweep is the safety net, also after a server restart.
/// </summary>
public sealed class TerminalOutboxSweepService(TerminalOutbox outbox, TimeProvider time, ILogger<TerminalOutboxSweepService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            do
            {
                try
                {
                    await outbox.SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The terminal delivery sweep failed; it runs again shortly.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}
