using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Publishes the bot's command menu (<c>setMyCommands</c>) once at startup, so Telegram clients offer the
/// current commands instead of whatever was set before. A failure is logged and ignored: the commands
/// work without the menu.
/// </summary>
public sealed class TelegramCommandMenuService(ITelegramApi telegram, ILogger<TelegramCommandMenuService> logger) : BackgroundService
{
    public static readonly IReadOnlyList<TelegramCommand> Commands =
    [
        new("panel", "Live dashboard with buttons"),
        new("work", "Work mode: drive a terminal tab"),
        new("home", "Assistant mode"),
        new("asistente", "Your assistant (its topic in topic mode)"),
        new("pcs", "Your PCs"),
        new("pc", "Select a PC: /pc <name>"),
        new("tabs", "Terminal tabs"),
        new("tab", "Select a tab: /tab <number|title>"),
        new("clear", "Clear the tab (Work) or start fresh (Assistant)"),
        new("new", "Start a fresh conversation"),
        new("workoff", "Turn Work off: only the assistant runs"),
        new("workon", "Turn Work back on"),
        new("echo", "Show your terminal prompts here: /echo on|off"),
        new("sleep", "Put the assistant to sleep"),
        new("wake", "Wake the assistant up"),
        new("status", "Are your agents online?"),
        new("queue", "Texts waiting for your terminals"),
        new("topics_reset", "Delete the bot's topics and start them from zero"),
        new("help", "What the bot can do"),
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await telegram.SetMyCommandsAsync(Commands, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Setting the Telegram command menu failed; the commands still work.");
        }
    }
}
