namespace Maiordomus.Application.Features.Conversations.BuildConversationContext;

/// <param name="Context">The block a fresh session gets in front of the user's message; null when not asked for.</param>
/// <param name="Missed">Turns were answered after <c>CatchUpAfter</c>: the resumed session did not see them.</param>
/// <param name="CatchUp">Those turns as a block, or null when there are none or they do not fit (then start fresh).</param>
/// <param name="SummaryDue">Enough turns were answered since the summary (or the reset) that Claude should update it.</param>
public sealed record BuildConversationContextResponse(string? Context, bool Missed, string? CatchUp, bool SummaryDue);
