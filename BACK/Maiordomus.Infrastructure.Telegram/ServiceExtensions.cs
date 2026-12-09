using Maiordomus.Application.Common.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Telegram.Bot;

namespace Maiordomus.Infrastructure.Telegram;

public static class ServiceExtensions
{
    /// <summary>Configuration key of the bot token (<c>TELEGRAM_BOT_TOKEN</c>).</summary>
    public const string BotTokenKey = "Telegram:BotToken";

    /// <summary>
    /// Registers the bot when a token is configured. Without one the server still runs (web panel,
    /// agent, MCP); nobody can be reached on Telegram and linking answers an error.
    /// </summary>
    public static IServiceCollection AddMaiordomusTelegram(this IServiceCollection services, IConfiguration configuration)
    {
        var token = configuration[BotTokenKey];
        if (string.IsNullOrWhiteSpace(token))
        {
            services.AddSingleton<ITelegramBotInfo, DisabledTelegramBotInfo>();
            services.AddSingleton<IUserNotifier, DisabledUserNotifier>();
            services.AddSingleton<ITerminalConfirmations, DisabledTerminalConfirmations>();
            return services;
        }

        services.AddSingleton<ITelegramBotClient>(_ => new TelegramBotClient(token, TelegramHttp.CreateClient()));
        services.AddSingleton<TelegramBotApi>();
        services.AddSingleton<ITelegramApi>(sp => sp.GetRequiredService<TelegramBotApi>());
        services.AddSingleton<ITelegramBotInfo>(sp => sp.GetRequiredService<TelegramBotApi>());
        services.AddSingleton<TelegramHealth>();
        services.AddSingleton<TelegramTopics>();
        services.AddSingleton<TelegramBackgroundWork>();
        services.AddSingleton<TelegramWorkingIndicator>();
        // Voice notes need an ISpeechTranscriber (Infrastructure.Transcription); without one they are answered "not set up".
        services.AddSingleton(TelegramVoiceNoteLimits.FromConfiguration(configuration));
        services.AddSingleton<TelegramVoiceNotes>();
        services.AddSingleton<TelegramChatChannel>();
        services.AddSingleton<IChatChannel>(sp => sp.GetRequiredService<TelegramChatChannel>());
        services.AddSingleton<IUserNotifier, TelegramUserNotifier>();
        services.AddSingleton<TelegramWorkspace>();
        services.AddSingleton<IWorkspaceEvents>(sp => sp.GetRequiredService<TelegramWorkspace>());
        services.AddSingleton<ITerminalDeliveryNotices>(sp => sp.GetRequiredService<TelegramWorkspace>());
        services.AddHostedService<TerminalOutboxSweepService>();
        services.AddSingleton<ITerminalConfirmations, TelegramTerminalConfirmations>();
        services.AddScoped<TelegramUpdateHandler>();
        // Before the polling service: hosted services stop in reverse order, so voice notes drain once polling has stopped.
        services.AddHostedService<TelegramVoiceNotesShutdown>();
        services.AddHostedService<TelegramPollingService>();
        services.AddHostedService<TelegramCommandMenuService>();
        return services;
    }
}
