namespace Maiordomus.Agent.Application.Updates;

/// <summary>
/// Runs beside <c>run</c>: checks for a newer agent at startup and then once every <see cref="Interval"/>, and reports
/// it when there is one. The first report goes to <c>firstNotice</c> (a visible block in an interactive console),
/// later ones to the log, so a long-running headless agent mentions an available update once a day. A check that
/// failed is retried after <see cref="RetryInterval"/>.
/// </summary>
internal sealed class UpdateWatcher(IUpdateChecker checker, TimeProvider time, Action<string> firstNotice, Action<string> log)
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    /// <summary>Returns when <paramref name="ct"/> is cancelled; never throws.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var report = firstNotice;
        while (!ct.IsCancellationRequested)
        {
            var result = await checker.CheckAsync(force: false, ct);
            if (result.UpdateAvailable && !ct.IsCancellationRequested)
            {
                report(result.Notice);
            }

            report = log;
            try
            {
                await Task.Delay(result.LatestVersion is null ? RetryInterval : Interval, time, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
