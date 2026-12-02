namespace Maiordomus.Application.Exceptions;

/// <summary>The caller wrote over a newer version than the one it read. Answered 409 with the error envelope.</summary>
public sealed class ConflictException(string code) : BusinessException(code);
