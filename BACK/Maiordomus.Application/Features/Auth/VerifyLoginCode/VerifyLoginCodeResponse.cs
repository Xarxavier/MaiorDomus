using Maiordomus.Application.Features.Auth.GetMe;

namespace Maiordomus.Application.Features.Auth.VerifyLoginCode;

/// <summary>The proven user; the host turns it into a session cookie.</summary>
public sealed record VerifyLoginCodeResponse(GetMeResponse User);
