using Maiordomus.Application.Common.Abstractions;

namespace Maiordomus.Application.Features.Conversations.SaveConversationSummary;

/// <param name="UserId">The token's owner.</param>
/// <param name="Summary">Claude's summary of the conversation so far.</param>
/// <param name="Run">The relay's view of the in-flight run, when it has one (which machine, and whether it started tainted).</param>
public sealed record SaveConversationSummaryRequest(Guid UserId, string Summary, InFlightRun? Run = null);
