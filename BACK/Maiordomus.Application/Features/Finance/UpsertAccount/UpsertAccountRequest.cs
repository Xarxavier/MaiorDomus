namespace Maiordomus.Application.Features.Finance.UpsertAccount;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
/// <param name="Id">An existing account to update (and possibly rename); null matches by name instead.</param>
/// <param name="Type">checking, savings, cash, credit, investment or other.</param>
/// <param name="Currency">ISO 4217 code, any case.</param>
public sealed record UpsertAccountRequest(Guid UserId, Guid? Id, string? Name, string? Type, string? Currency);
