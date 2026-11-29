namespace Maiordomus.Application.Features.Auth.VerifyLoginCode;

public sealed record VerifyLoginCodeRequest(string? Email, string? Code);
