namespace Maiordomus.Application.Features.Auth.GetMe;

/// <param name="UserId">Taken from the authenticated principal, never from the request body.</param>
public sealed record GetMeRequest(Guid UserId);
