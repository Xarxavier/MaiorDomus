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

    // Notes
    public const string NoteTitleRequired = "msnNoteTitleRequired";
    public const string NoteTitleTooLong = "msnNoteTitleTooLong";
    public const string NoteContentRequired = "msnNoteContentRequired";
    public const string NoteContentTooLong = "msnNoteContentTooLong";
    public const string NoteNotFound = "msnNoteNotFound";

    // Reminders
    public const string ReminderTextRequired = "msnReminderTextRequired";
    public const string ReminderTextTooLong = "msnReminderTextTooLong";
    public const string ReminderInPast = "msnReminderInPast";
    public const string ReminderNotFound = "msnReminderNotFound";

    // Finance
    public const string CurrencyInvalid = "msnCurrencyInvalid";
    public const string CurrencyMismatch = "msnCurrencyMismatch";
    public const string FinanceAccountNameRequired = "msnFinanceAccountNameRequired";
    public const string FinanceAccountNameTooLong = "msnFinanceAccountNameTooLong";
    public const string FinanceAccountNameTaken = "msnFinanceAccountNameTaken";
    public const string FinanceAccountTypeInvalid = "msnFinanceAccountTypeInvalid";
    public const string FinanceAccountCurrencyLocked = "msnFinanceAccountCurrencyLocked";
    public const string FinanceAccountNotFound = "msnFinanceAccountNotFound";
    public const string FinanceAmountInvalid = "msnFinanceAmountInvalid";
    public const string FinanceCategoryRequired = "msnFinanceCategoryRequired";
    public const string FinanceCategoryTooLong = "msnFinanceCategoryTooLong";
    public const string FinanceDescriptionTooLong = "msnFinanceDescriptionTooLong";
    public const string FinanceDateRangeInvalid = "msnFinanceDateRangeInvalid";
    public const string FinanceBudgetLimitInvalid = "msnFinanceBudgetLimitInvalid";
    public const string FinanceMonthInvalid = "msnFinanceMonthInvalid";
}
