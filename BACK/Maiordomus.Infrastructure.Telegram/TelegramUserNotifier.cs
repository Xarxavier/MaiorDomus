using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Pushes server-initiated messages (due reminders...) to the user's linked chat. A singleton, so it
/// opens its own scope for the database lookup and can be called from background workers.
/// </summary>
public sealed class TelegramUserNotifier(IServiceScopeFactory scopes, TelegramChatChannel channel) : IUserNotifier
{
    public async Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct)
    {
        long? chatId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            chatId = (await scope.ServiceProvider.GetRequiredService<IGetTelegramChatHandler>()
                .ExecuteAsync(ct, new GetTelegramChatRequest(userId))).ChatId;
        }

        return chatId is { } chat && await channel.SendAsync(chat.ToString(CultureInfo.InvariantCulture), text, ct);
    }
}

/// <summary>Used when no bot token is configured: there is no channel to reach anybody on.</summary>
public sealed class DisabledUserNotifier : IUserNotifier
{
    public Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct) => Task.FromResult(false);
}
