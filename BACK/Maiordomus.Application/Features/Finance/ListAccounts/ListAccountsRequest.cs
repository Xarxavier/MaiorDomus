namespace Maiordomus.Application.Features.Finance.ListAccounts;

/// <param name="UserId">The authenticated owner, taken from the principal.</param>
public sealed record ListAccountsRequest(Guid UserId);
