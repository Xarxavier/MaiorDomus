using System.Globalization;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Workspace;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// A message the bot received. <see cref="Text"/> is null for anything that is not text (photos, stickers...).
/// <see cref="IsPrivateChat"/> is false for groups, supergroups and channels, where anyone in the chat could
/// speak for the linked user.
/// </summary>
public sealed record TelegramIncomingMessage(long ChatId, int MessageId, string? Text, bool IsPrivateChat);

/// <summary>A press on one of the bot's inline buttons. <see cref="Data"/> is untrusted: the client can send anything.</summary>
public sealed record TelegramIncomingCallback(string Id, long ChatId, string? Data, bool IsPrivateChat);

/// <summary>
/// The bot's behavior for one incoming message or button press. Chat text is untrusted: it is stored and
/// relayed but never logged, and a chat that is not linked to a user, or is not a private chat, gets one
/// fixed reply and reaches nothing else. In Work mode plain text is typed into the selected terminal tab;
/// in Assistant mode it is queued for the agent's restricted Claude.
/// </summary>
public sealed class TelegramUpdateHandler(
    IResolveTelegramChatHandler resolveChat,
    ILinkTelegramChatHandler linkChat,
    IReceiveInboundMessageHandler receiveMessage,
    IResetConversationHandler resetConversation,
    IAgentRelay relay,
    ITelegramApi telegram,
    TelegramWorkspace workspace,
    TerminalActions terminalActions,
    IOptions<AppOptions> appOptions,
    ILogger<TelegramUpdateHandler> logger)
{
    public async Task HandleAsync(TelegramIncomingMessage message, CancellationToken ct)
    {
        if (!message.IsPrivateChat)
        {
            // In a group anyone could send "/start <code>" or speak for a linked user, so nothing from a
            // non-private chat is trusted: one fixed reply, no linking, no lookup, no relay.
            logger.LogInformation("Ignored a Telegram message from non-private chat {ChatId}.", message.ChatId);
            await ReplyAsync(message.ChatId, TelegramBotTexts.PrivateChatOnly, ct);
            return;
        }

        var publicBaseUrl = appOptions.Value.PublicBaseUrl;
        var (command, argument) = ParseCommand(message.Text);

        if (command == "/start" && argument is not null)
        {
            var linked = await linkChat.ExecuteAsync(ct, new LinkTelegramChatRequest(message.ChatId, argument));
            logger.LogInformation("Telegram link attempt from chat {ChatId}: {Outcome}.", message.ChatId, linked.Linked ? "linked" : "rejected");
            await ReplyAsync(message.ChatId, linked.Linked ? TelegramBotTexts.Linked : TelegramBotTexts.InvalidLinkCode(publicBaseUrl), ct);
            return;
        }

        var userId = (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(message.ChatId))).UserId;
        if (userId is not { } user)
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.NotLinked(publicBaseUrl), ct);
            return;
        }

        switch (command)
        {
            case null when message.Text is null:
                await ReplyAsync(message.ChatId, TelegramBotTexts.OnlyText, ct);
                return;
            case null:
                await TextAsync(user, message, message.Text, ct);
                return;
            case "/new":
                await NewConversationAsync(user, message.ChatId, ct);
                return;
            case "/clear":
                if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
                {
                    await ReplyAsync(message.ChatId, await workspace.ClearTabAsync(user, ct), ct);
                }
                else
                {
                    await NewConversationAsync(user, message.ChatId, ct);
                }

                return;
            case "/status":
                await ReplyAsync(message.ChatId, TelegramBotTexts.Status(relay.GetPresence(user), relay.GetMachines(user)), ct);
                return;
            case "/panel" or "/pcs" or "/tabs":
                await workspace.SendDashboardAsync(user, message.ChatId, ct);
                return;
            case "/pc" when argument is not null:
                await ReplyAsync(message.ChatId, await SelectMachineByNameAsync(user, argument, ct), ct);
                return;
            case "/pc":
                await workspace.SendDashboardAsync(user, message.ChatId, ct);
                return;
            case "/tab" when argument is not null:
                await ReplyAsync(message.ChatId, await SelectTabByNameAsync(user, argument, ct), ct);
                return;
            case "/tab":
                await workspace.SendDashboardAsync(user, message.ChatId, ct);
                return;
            case "/work":
                await ReplyAsync(message.ChatId, await workspace.SetModeAsync(user, WorkspaceMode.Work, ct), ct);
                return;
            case "/home":
                await ReplyAsync(message.ChatId, await workspace.SetModeAsync(user, WorkspaceMode.Assistant, ct), ct);
                return;
            case "/help":
                await ReplyAsync(message.ChatId, TelegramBotTexts.Help, ct);
                return;
            default:
                // In Work mode other slash commands belong to the Claude in the tab (/compact, /model...).
                if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
                {
                    await TextAsync(user, message, message.Text!, ct);
                    return;
                }

                await ReplyAsync(message.ChatId, TelegramBotTexts.Help, ct);
                return;
        }
    }

    /// <summary>
    /// A button press. It is always answered (or the client keeps spinning); what it does is resolved
    /// against the pressing chat's own user, whatever the data says.
    /// </summary>
    public async Task HandleCallbackAsync(TelegramIncomingCallback callback, CancellationToken ct)
    {
        if (!callback.IsPrivateChat)
        {
            await telegram.AnswerCallbackAsync(callback.Id, TelegramBotTexts.PrivateChatOnly, ct);
            return;
        }

        var userId = (await resolveChat.ExecuteAsync(ct, new ResolveTelegramChatRequest(callback.ChatId))).UserId;
        if (userId is not { } user)
        {
            await telegram.AnswerCallbackAsync(callback.Id, TelegramBotTexts.NotLinked(appOptions.Value.PublicBaseUrl), ct);
            return;
        }

        var data = TelegramCallbacks.Parse(callback.Data);
        var answer = data is null ? TelegramBotTexts.UnknownButton : await ApplyAsync(user, callback.ChatId, data, ct);
        await telegram.AnswerCallbackAsync(callback.Id, answer, ct);
    }

    private async Task<string?> ApplyAsync(Guid user, long chatId, TelegramCallbackData data, CancellationToken ct)
    {
        switch (data.Action)
        {
            case TelegramCallbackAction.Work:
                return await workspace.SetModeAsync(user, WorkspaceMode.Work, ct);
            case TelegramCallbackAction.Home:
                return await workspace.SetModeAsync(user, WorkspaceMode.Assistant, ct);
            case TelegramCallbackAction.Refresh:
                _ = workspace.RefreshAsync(user);
                return null;
            case TelegramCallbackAction.Clear:
                if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
                {
                    return await workspace.ClearTabAsync(user, ct);
                }

                await NewConversationAsync(user, chatId: null, ct);
                return TelegramBotTexts.NewConversation;
            case TelegramCallbackAction.SelectMachine:
                return workspace.FindMachine(user, data.MachineKey!) is { } machine
                    ? await workspace.SelectMachineAsync(user, machine, ct)
                    : TelegramBotTexts.UnknownPc;
            case TelegramCallbackAction.SelectTab:
                var view = await workspace.ViewAsync(user, ct);
                return view.Machine is { } current && TelegramWorkspace.FindTab(current, data.TabKey!) is { } tab
                    ? await workspace.SelectTabAsync(user, current, tab, ct)
                    : TelegramBotTexts.UnknownTab;
            case TelegramCallbackAction.ConfirmAction or TelegramCallbackAction.CancelAction:
                // Runs in the background (a clone can take minutes); its result is posted to the chat.
                return terminalActions.Decide(user, data.ActionKey!, data.Action == TelegramCallbackAction.ConfirmAction).Text;
            case TelegramCallbackAction.GoTo or TelegramCallbackAction.Answer:
                if (workspace.FindMachine(user, data.MachineKey!) is not { } target || TelegramWorkspace.FindTab(target, data.TabKey!) is not { } targetTab)
                {
                    return TelegramBotTexts.UnknownTab;
                }

                return data.Action == TelegramCallbackAction.GoTo
                    ? await workspace.GoToAsync(user, target, targetTab, ct)
                    : await workspace.AnswerAsync(user, target, targetTab, data.Choice!, ct);
            default:
                return TelegramBotTexts.UnknownButton;
        }
    }

    private async Task<string> SelectMachineByNameAsync(Guid user, string name, CancellationToken ct) =>
        relay.GetMachines(user).FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) is { } machine
            ? await workspace.SelectMachineAsync(user, machine, ct)
            : TelegramBotTexts.UnknownPc;

    /// <summary><c>/tab 2</c> picks the second tab as the dashboard lists it; otherwise the title, exact first, then prefix.</summary>
    private async Task<string> SelectTabByNameAsync(Guid user, string argument, CancellationToken ct)
    {
        var view = await workspace.ViewAsync(user, ct);
        if (view.Machine is not { BridgeAvailable: true } machine)
        {
            return TelegramBotTexts.WorkUnavailable;
        }

        var tabs = machine.Tabs;
        var tab = int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 1 && index <= tabs.Count
            ? tabs[index - 1]
            : tabs.FirstOrDefault(t => string.Equals(TelegramDashboard.TitleOf(t), argument, StringComparison.OrdinalIgnoreCase))
              ?? tabs.FirstOrDefault(t => TelegramDashboard.TitleOf(t).StartsWith(argument, StringComparison.OrdinalIgnoreCase));
        return tab is null ? TelegramBotTexts.UnknownTab : await workspace.SelectTabAsync(user, machine, tab, ct);
    }

    private async Task TextAsync(Guid user, TelegramIncomingMessage message, string text, CancellationToken ct)
    {
        if ((await workspace.ViewAsync(user, ct)).Mode == WorkspaceMode.Work)
        {
            // Work-mode text is typed into the user's own terminal and not stored: it is not a prompt for the assistant.
            if (await workspace.SendTextAsync(user, text, ct) is { } problem)
            {
                await ReplyAsync(message.ChatId, problem, ct);
            }

            return;
        }

        await RelayAsync(user, message, text, ct);
    }

    private async Task NewConversationAsync(Guid user, long? chatId, CancellationToken ct)
    {
        var reset = await resetConversation.ExecuteAsync(ct, new ResetConversationRequest(user, ConversationChannels.Telegram));
        if (reset.ConversationId is { } conversationId)
        {
            await relay.ResetAsync(user, conversationId, ct);
        }

        if (chatId is { } chat)
        {
            await ReplyAsync(chat, TelegramBotTexts.NewConversation, ct);
        }
    }

    private async Task RelayAsync(Guid user, TelegramIncomingMessage message, string text, CancellationToken ct)
    {
        var chatId = message.ChatId.ToString(CultureInfo.InvariantCulture);
        // Telegram message ids are unique per chat only, so the chat id makes them unique per channel.
        var received = await receiveMessage.ExecuteAsync(ct, new ReceiveInboundMessageRequest(
            user, ConversationChannels.Telegram, chatId, $"{chatId}:{message.MessageId}", text));
        if (received.Duplicate)
        {
            logger.LogInformation("Ignored a repeated Telegram message {MessageId} from chat {ChatId}.", message.MessageId, message.ChatId);
            return;
        }

        if (!await relay.PromptQueuedAsync(user, ct))
        {
            await ReplyAsync(message.ChatId, TelegramBotTexts.Offline, ct);
        }
    }

    private async Task ReplyAsync(long chatId, string text, CancellationToken ct)
    {
        foreach (var chunk in TelegramText.Split(text))
        {
            await telegram.SendMessageAsync(chatId, chunk, ct);
        }
    }

    /// <summary>
    /// "/cmd@BotName arg" → ("/cmd", "arg"). Plain text yields no command. The argument is null when empty.
    /// </summary>
    private static (string? Command, string? Argument) ParseCommand(string? text)
    {
        var trimmed = text?.Trim();
        if (trimmed is null || !trimmed.StartsWith('/'))
        {
            return (null, null);
        }

        var space = trimmed.IndexOfAny([' ', '\n', '\t']);
        var head = space < 0 ? trimmed : trimmed[..space];
        var argument = space < 0 ? null : trimmed[(space + 1)..].Trim();
        var mention = head.IndexOf('@');
        var command = (mention < 0 ? head : head[..mention]).ToLowerInvariant();
        return (command, string.IsNullOrEmpty(argument) ? null : argument);
    }
}
