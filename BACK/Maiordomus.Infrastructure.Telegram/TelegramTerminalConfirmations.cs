using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Telegram.GetTelegramChat;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Asks the user, in their linked private chat, to confirm an action their Claude requested. The buttons
/// carry only the action's short key (<see cref="TelegramCallbacks.ConfirmAction"/>); the press is resolved
/// among the pressing chat's own user's pending actions, so only the owner's chat can confirm.
/// </summary>
/// <remarks>In topic mode the question goes to the assistant's topic: it is the assistant that asked for the action.</remarks>
public sealed class TelegramTerminalConfirmations(ITelegramApi telegram, IServiceScopeFactory scopes, TelegramTopics? topics = null) : ITerminalConfirmations
{
    public const string ConfirmLabel = "✅ Hacer";
    public const string CancelLabel = "❌ Cancelar";

    public async Task<bool> AskAsync(Guid userId, string actionKey, string text, CancellationToken ct)
    {
        long? chatId;
        await using (var scope = scopes.CreateAsyncScope())
        {
            chatId = (await scope.ServiceProvider.GetRequiredService<IGetTelegramChatHandler>()
                .ExecuteAsync(ct, new GetTelegramChatRequest(userId))).ChatId;
        }

        if (chatId is not { } chat)
        {
            return false;
        }

        // Never cut: the user must see everything they confirm. TerminalActions builds messages that fit.
        if (text.Length > TelegramText.MaxLength)
        {
            throw new BusinessException(ErrorCodes.TerminalRequestTooLong);
        }

        if (topics is not null && await topics.EnabledAsync(ct))
        {
            await topics.SendToAssistantAsync(userId, chat, text, Keyboard(actionKey), ct);
            return true;
        }

        await telegram.SendMessageAsync(chat, text, Keyboard(actionKey), ct);
        return true;
    }

    public static TelegramKeyboard Keyboard(string actionKey) =>
        new([[new TelegramButton(ConfirmLabel, TelegramCallbacks.ConfirmAction(actionKey)), new TelegramButton(CancelLabel, TelegramCallbacks.CancelAction(actionKey))]]);
}

/// <summary>Used when no bot token is configured: there is no chat to confirm on, so terminal actions are refused.</summary>
public sealed class DisabledTerminalConfirmations : ITerminalConfirmations
{
    public Task<bool> AskAsync(Guid userId, string actionKey, string text, CancellationToken ct) => Task.FromResult(false);
}
