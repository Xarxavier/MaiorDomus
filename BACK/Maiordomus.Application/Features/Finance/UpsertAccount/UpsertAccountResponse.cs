namespace Maiordomus.Application.Features.Finance.UpsertAccount;

/// <param name="Created">False when an existing account was updated.</param>
public sealed record UpsertAccountResponse(Guid Id, string Name, string Type, string Currency, bool Created);
