namespace Maiordomus.Application.Features.Memory.GetContext;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Limit">Defaults to 20; clamped to 1..20.</param>
public sealed record GetContextRequest(Guid UserId, int? Limit = null);
