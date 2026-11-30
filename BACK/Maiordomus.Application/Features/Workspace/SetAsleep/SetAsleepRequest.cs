namespace Maiordomus.Application.Features.Workspace.SetAsleep;

public sealed record SetAsleepRequest(Guid UserId, bool Asleep);
