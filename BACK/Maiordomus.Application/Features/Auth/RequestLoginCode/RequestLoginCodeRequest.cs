namespace Maiordomus.Application.Features.Auth.RequestLoginCode;

/// <param name="Email">Address the code should be sent to.</param>
/// <param name="InvitationCode">Optional invitation that entitles a new address to a code.</param>
/// <param name="Ip">Client address, kept with the code for auditing.</param>
public sealed record RequestLoginCodeRequest(string? Email, string? InvitationCode, string? Ip);
