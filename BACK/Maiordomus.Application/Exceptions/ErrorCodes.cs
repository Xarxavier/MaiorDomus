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

    // Message reactions: the emoji is not a standard Telegram reaction, or the user has no message to react to.
    public const string ReactionEmojiNotAllowed = "msnReactionEmojiNotAllowed";
    public const string ReactionNoMessage = "msnReactionNoMessage";

    // Workspace (modes, machines, terminal tabs): a malformed machine name or tab id.
    public const string WorkspaceSelectionInvalid = "msnWorkspaceSelectionInvalid";

    // Notifications pushed by local tools through POST /api/notify.
    public const string NotifyTextRequired = "msnNotifyTextRequired";
    public const string NotifyTextTooLong = "msnNotifyTextTooLong";

    // Terminal tools (MCP): which machine, which tab, what to type, what to clone, and the confirmation step.
    public const string TerminalNoMachine = "msnTerminalNoMachine";
    public const string TerminalMachineNotFound = "msnTerminalMachineNotFound";
    public const string TerminalMachineOffline = "msnTerminalMachineOffline";
    public const string TerminalNoTerminal = "msnTerminalNoTerminal";
    public const string TerminalTabNotFound = "msnTerminalTabNotFound";
    public const string TerminalTextInvalid = "msnTerminalTextInvalid";
    public const string TerminalShellModeNotAllowed = "msnTerminalShellModeNotAllowed";
    public const string TerminalPathInvalid = "msnTerminalPathInvalid";
    public const string TerminalTitleInvalid = "msnTerminalTitleInvalid";
    public const string TerminalAgentUnavailable = "msnTerminalAgentUnavailable";
    public const string TerminalConfirmationUnavailable = "msnTerminalConfirmationUnavailable";
    public const string TerminalTooManyPending = "msnTerminalTooManyPending";
    public const string TerminalRequestTooLong = "msnTerminalRequestTooLong";
    public const string TerminalUpdateUnsupported = "msnTerminalUpdateUnsupported";

    // terminal_update: the machine's Maiordomus agent is older than 0.7.0 and cannot update the terminal (maiordomus-agent update).
    public const string TerminalUpdateAgentTooOld = "msnTerminalUpdateAgentTooOld";
    public const string RepoUrlInvalid = "msnRepoUrlInvalid";
    public const string RepoAlreadyExists = "msnRepoAlreadyExists";

    // The user turned Work mode off (/workoff) or put the assistant to sleep: no terminal tool runs.
    public const string WorkDisabled = "msnWorkDisabled";

    // The agent WebSocket upgrade is refused (409) while the user's assistant is asleep.
    public const string AgentAsleep = "msnAgentAsleep";

    // Agent vault (client-side encrypted blob): none stored yet, empty or oversized blob, or written over a newer revision (409).
    public const string VaultNotFound = "msnVaultNotFound";
    public const string VaultBlobRequired = "msnVaultBlobRequired";
    public const string VaultBlobTooLarge = "msnVaultBlobTooLarge";
    public const string VaultRevisionConflict = "msnVaultRevisionConflict";

    // Voice notes: the server transcribes them before they reach Claude. Not configured (TRANSCRIPTION_URL unset), the
    // service unreachable or failing (5xx), too slow, or refusing the audio (4xx, unreadable answer); a note over the caps;
    // the server's transcription queue full; a user over the rate limit of voice notes.
    public const string TranscriptionDisabled = "msnTranscriptionDisabled";
    public const string TranscriptionUnavailable = "msnTranscriptionUnavailable";
    public const string TranscriptionTimeout = "msnTranscriptionTimeout";
    public const string TranscriptionFailed = "msnTranscriptionFailed";
    public const string VoiceTooLong = "msnVoiceTooLong";
    public const string VoiceTooLarge = "msnVoiceTooLarge";
    public const string TranscriptionBusy = "msnTranscriptionBusy";
    public const string VoiceRateLimited = "msnVoiceRateLimited";

    // Assistant conversation tools (MCP): no prompt in flight to attach a summary to; a summary from a run that read email;
    // an empty or too long summary; a search query with no words or a history cursor that is not one of ours.
    public const string ConversationNoCurrentPrompt = "msnConversationNoCurrentPrompt";
    public const string ConversationSummaryTainted = "msnConversationSummaryTainted";
    public const string ConversationSummaryRequired = "msnConversationSummaryRequired";
    public const string ConversationSummaryTooLong = "msnConversationSummaryTooLong";
    public const string ConversationQueryInvalid = "msnConversationQueryInvalid";

    // conversation_search could not run (the database failed or the query hit its time limit); retry later.
    public const string ConversationSearchUnavailable = "msnConversationSearchUnavailable";
}
