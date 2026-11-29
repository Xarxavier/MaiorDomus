namespace Maiordomus.Application.Features.Auth.VerifyLoginCode;

public interface IVerifyLoginCodeHandler
{
    /// <summary>
    /// Exchanges a sign-in code for the user it proves. Every failure (unknown address, wrong, expired,
    /// used or exhausted code, spent invitation) throws the same msnInvalidCode, so callers cannot tell
    /// which condition failed. Creates the user on a first sign-in through an invitation or the bootstrap admin.
    /// </summary>
    Task<VerifyLoginCodeResponse> ExecuteAsync(CancellationToken ct, VerifyLoginCodeRequest request);
}
