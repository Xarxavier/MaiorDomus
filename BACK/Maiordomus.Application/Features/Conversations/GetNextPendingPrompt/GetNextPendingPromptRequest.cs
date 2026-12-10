namespace Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="Reconnected">True right after the agent (re)connects: a prompt still in flight is sent again.</param>
/// <param name="Machine">
/// The machine the prompt goes to, picked before the claim: its own Claude session is the one resumed. Null counts as
/// <see cref="Common.Workspace.BridgeRules.DefaultMachine"/>.
/// </param>
/// <param name="WantsContext">
/// That machine's agent announced the <c>context</c> capability: the prompt carries the conversation's context, a catch-up
/// of turns answered elsewhere and whether the summary is due. Older agents get none and resume their session as is.
/// </param>
public sealed record GetNextPendingPromptRequest(Guid UserId, bool Reconnected, string? Machine = null, bool WantsContext = false);
