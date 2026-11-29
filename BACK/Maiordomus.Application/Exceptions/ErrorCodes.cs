namespace Maiordomus.Application.Exceptions;

/// <summary>
/// Stable error codes returned in the API error envelope. Never rename a published code: the
/// frontend and the agent map them. Add new ones per feature, prefixed with <c>msn</c>.
/// </summary>
public static class ErrorCodes
{
    public const string GeneralError = "msnGeneralError";
    public const string BusinessException = "msnBusinessException";
    public const string BadRequest = "msnBadRequest";
    public const string Unauthorized = "msnUnauthorized";
}
