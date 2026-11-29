using Maiordomus.Application.Features.Reminders.DispatchDueReminders;

namespace Maiordomus.Host.Reminders;

/// <summary>
/// Pushes due reminders for the lifetime of the host. Polling the table (instead of in-process timers
/// per reminder) means reminders created before a restart still fire after it. Assumes a single host
/// instance: two instances would each push the same due reminder.
/// </summary>
public sealed class ReminderDispatchWorker(
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<ReminderDispatchWorker> logger) : BackgroundService
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, time);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IDispatchDueRemindersHandler>()
                    .ExecuteAsync(stoppingToken, new DispatchDueRemindersRequest());
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A database outage must not kill the worker; the next tick tries again.
                logger.LogError(ex, "Reminder dispatch failed.");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
