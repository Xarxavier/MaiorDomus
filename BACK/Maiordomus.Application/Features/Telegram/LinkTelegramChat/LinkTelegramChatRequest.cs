namespace Maiordomus.Application.Features.Telegram.LinkTelegramChat;

/// <param name="ChatId">The chat the <c>/start</c> command came from, as reported by Telegram.</param>
/// <param name="Code">The code the user typed; untrusted.</param>
public sealed record LinkTelegramChatRequest(long ChatId, string? Code);
