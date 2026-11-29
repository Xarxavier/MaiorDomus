namespace Maiordomus.Application.Exceptions;

/// <summary>
/// Stable error codes returned in the API error envelope. Never rename a published code: the
/// frontend and the agent map them. Add new ones per feature, prefixed with <c>msn</c>.
/// </summary>
public static class ErrorCodes
{
    public const string GeneralError = "msnGeneralError";
    public const string BusinessException = "msnBusinessException";
    public const string BadRequest = "msnBadRequest";
    public const string Unauthorized = "msnUnauthorized";

    // Auth: one code for every way a sign-in code can fail, so callers learn nothing about addresses.
    public const string InvalidEmail = "msnInvalidEmail";
    public const string InvalidCode = "msnInvalidCode";

    // Invitations
    public const string InvitationNoteTooLong = "msnInvitationNoteTooLong";

    // Personal access tokens
    public const string TokenNameRequired = "msnTokenNameRequired";
    public const string TokenNameTooLong = "msnTokenNameTooLong";
    public const string TokenNotFound = "msnTokenNotFound";

    // Telegram: no bot token configured, or the Bot API could not be reached to build the deep link.
    public const string TelegramDisabled = "msnTelegramDisabled";
    public const string TelegramUnavailable = "msnTelegramUnavailable";
    // Memory
    public const string MemoryTitleRequired = "msnMemoryTitleRequired";
    public const string MemoryTitleTooLong = "msnMemoryTitleTooLong";
    public const string MemoryContentRequired = "msnMemoryContentRequired";
    public const string MemoryInvalidType = "msnMemoryInvalidType";
    public const string MemoryTopicKeyTooLong = "msnMemoryTopicKeyTooLong";
    public const string MemoryQueryRequired = "msnMemoryQueryRequired";
    public const string MemoryNotFound = "msnMemoryNotFound";
}
