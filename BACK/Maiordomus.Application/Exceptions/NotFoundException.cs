namespace Maiordomus.Application.Exceptions;

/// <summary>The requested resource does not exist for this caller. Answered 404 with the error envelope.</summary>
public sealed class NotFoundException(string code) : BusinessException(code);
