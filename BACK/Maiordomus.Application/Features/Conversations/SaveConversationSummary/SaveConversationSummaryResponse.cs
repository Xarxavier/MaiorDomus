namespace Maiordomus.Application.Features.Conversations.SaveConversationSummary;

/// <param name="Updated">When the summary was saved.</param>
/// <param name="CoversUntil">The creation time of the prompt being answered: the summary covers turns up to it.</param>
public sealed record SaveConversationSummaryResponse(DateTimeOffset Updated, DateTimeOffset CoversUntil);
