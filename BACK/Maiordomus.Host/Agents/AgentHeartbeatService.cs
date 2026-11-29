namespace Maiordomus.Host.Agents;

/// <summary>Drives <see cref="AgentHub.TickAsync"/>: pings agents and enforces the in-flight timeout.</summary>
public sealed class AgentHeartbeatService(AgentHub hub, TimeProvider time, ILogger<AgentHeartbeatService> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await hub.TickAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A database outage must not stop the heartbeat; the next tick tries again.
                    logger.LogError(ex, "Agent heartbeat failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host shutting down.
        }
    }
}
