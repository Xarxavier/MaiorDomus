namespace Maiordomus.Application.Features.Conversations.CancelPendingPrompts;

/// <param name="Cancelled">How many prompts were waiting or in flight and will not be answered.</param>
public sealed record CancelPendingPromptsResponse(int Cancelled);
