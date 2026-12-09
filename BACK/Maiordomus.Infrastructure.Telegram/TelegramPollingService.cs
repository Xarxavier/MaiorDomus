using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Long-polls the Bot API for the lifetime of the host. Polling needs no public webhook URL, which
/// keeps self-hosting behind NAT possible. Updates are handled one at a time, in order, so a user's
/// messages are queued in the order they were sent.
/// </summary>
public sealed class TelegramPollingService(
    TelegramBotApi api,
    IServiceScopeFactory scopes,
    TimeProvider time,
    ILogger<TelegramPollingService> logger) : BackgroundService
{
    public static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>The voice note or audio file of a message (OGG/Opus voice, MP3/M4A audio), else null.</summary>
    public static TelegramVoice? VoiceOf(Message message) =>
        message.Voice is { } voice ? new TelegramVoice(voice.FileId, voice.Duration, voice.FileSize, voice.MimeType ?? "audio/ogg")
        : message.Audio is { } audio ? new TelegramVoice(audio.FileId, audio.Duration, audio.FileSize, audio.MimeType ?? "audio/mpeg")
        : null;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var offset = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var updates = await api.GetUpdatesAsync(offset, LongPoll, stoppingToken);
                foreach (var update in updates)
                {
                    // Acknowledged even when handling fails: a poison update must not block the bot forever.
                    offset = update.Id + 1;
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var handler = scope.ServiceProvider.GetRequiredService<TelegramUpdateHandler>();
                        if (update.Message is { } message)
                        {
                            await handler.HandleAsync(
                                new TelegramIncomingMessage(message.Chat.Id, message.Id, message.Text, message.Chat.Type == ChatType.Private, message.MessageThreadId,
                                    IsService: !TelegramIncomingMessage.IsContent(message.Type), TopicClosed: message.Type == MessageType.ForumTopicClosed,
                                    Voice: VoiceOf(message)), stoppingToken);
                        }
                        else if (update.CallbackQuery is { Message: { } pressedOn } callback)
                        {
                            await handler.HandleCallbackAsync(
                                new TelegramIncomingCallback(callback.Id, pressedOn.Chat.Id, callback.Data, pressedOn.Chat.Type == ChatType.Private, pressedOn.MessageThreadId), stoppingToken);
                        }
                        else if (update.StoppedMessageGeneration is { } stopped)
                        {
                            await handler.HandleGenerationStoppedAsync(
                                new TelegramGenerationStopped(stopped.Chat.Id, stopped.MessageThreadId, stopped.DraftId, stopped.Chat.Type == ChatType.Private), stoppingToken);
                        }
                        else if (update.CallbackQuery is { } orphan)
                        {
                            // A button on a message the bot can no longer see: nothing to resolve it against.
                            await api.AnswerCallbackAsync(orphan.Id, null, stoppingToken);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "Handling Telegram update {UpdateId} failed.", update.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Network or Bot API outage: keep the bot alive and try again shortly.
                logger.LogWarning(ex, "Telegram polling failed; retrying in {Delay}.", RetryDelay);
                try
                {
                    await Task.Delay(RetryDelay, time, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
