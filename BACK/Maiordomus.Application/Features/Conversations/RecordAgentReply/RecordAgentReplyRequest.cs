namespace Maiordomus.Application.Features.Conversations.RecordAgentReply;

/// <param name="UserId">The agent's owner, from its access token.</param>
/// <param name="PromptId">The inbound message the agent answers (the prompt frame id).</param>
/// <param name="Tainted">The run had email content in its context: the session must stay restricted.</param>
/// <param name="Machine">
/// The machine of the connection that sent the reply (never a field of the frame): its session row is the one updated.
/// Null counts as <see cref="Common.Workspace.BridgeRules.DefaultMachine"/>.
/// </param>
public sealed record RecordAgentReplyRequest(Guid UserId, Guid PromptId, string Text, string? SessionId, bool Tainted = false, string? Machine = null);
