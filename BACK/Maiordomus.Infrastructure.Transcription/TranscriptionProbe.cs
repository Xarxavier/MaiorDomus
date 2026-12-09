using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Transcription;

/// <summary>
/// Checks the transcription service every <see cref="Interval"/> and logs only when its availability changes (a Warning
/// when it goes down, an Information when it comes back), so an outage shows in the log before a user's voice note runs
/// into it. Not part of <c>/health</c>: voice notes are optional and a public endpoint does not need to tell their state.
/// </summary>
public sealed class TranscriptionProbe(HttpSpeechTranscriber transcriber, TimeProvider time, ILogger<TranscriptionProbe> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>The last check's outcome; null before the first one.</summary>
    public bool? Available { get; private set; }

    /// <summary>Checks once and logs a change of availability. Never throws, except when <paramref name="ct"/> is cancelled.</summary>
    public async Task ProbeAsync(CancellationToken ct)
    {
        var available = await transcriber.CheckAsync(ct);
        if (available == Available)
        {
            return;
        }

        if (available)
        {
            logger.LogInformation("The transcription service is available.");
        }
        else
        {
            logger.LogWarning("The transcription service is unavailable: voice notes are answered with an error until it is back.");
        }

        Available = available;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ProbeAsync(stoppingToken);
                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host stopping.
        }
    }
}
