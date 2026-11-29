namespace Maiordomus.Application.Exceptions;

/// <summary>
/// A rule the caller broke. The message is always a stable code from <see cref="ErrorCodes"/>,
/// which the API returns as-is and the frontend maps to user-facing text.
/// </summary>
public class BusinessException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
