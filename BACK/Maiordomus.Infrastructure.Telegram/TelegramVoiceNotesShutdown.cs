using Microsoft.Extensions.Hosting;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Ties voice notes in progress to the host's lifetime: on stop they are drained, then interrupted with a notice
/// (<see cref="TelegramVoiceNotes.StopAsync"/>). Registered before <see cref="TelegramPollingService"/>, so it stops after
/// it: polling no longer brings new voice notes while they drain.
/// </summary>
public sealed class TelegramVoiceNotesShutdown(TelegramVoiceNotes voiceNotes) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => voiceNotes.StopAsync(cancellationToken);
}
