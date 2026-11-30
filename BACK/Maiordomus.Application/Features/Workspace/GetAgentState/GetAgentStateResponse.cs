namespace Maiordomus.Application.Features.Workspace.GetAgentState;

/// <param name="Awake">False after <c>/sleep</c>: the agent stays disconnected and keeps polling.</param>
/// <param name="WorkEnabled">Whether the agent may run its terminal bridges; always false while asleep.</param>
public sealed record GetAgentStateResponse(bool Awake, bool WorkEnabled);
