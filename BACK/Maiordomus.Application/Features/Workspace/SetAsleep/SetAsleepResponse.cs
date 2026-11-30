namespace Maiordomus.Application.Features.Workspace.SetAsleep;

/// <param name="Changed">False when the assistant was already in the requested state.</param>
public sealed record SetAsleepResponse(bool Changed);
