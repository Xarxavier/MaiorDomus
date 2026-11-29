namespace Maiordomus.Application.Features.Finance.ListAccounts;

public sealed record ListAccountsResponse(IReadOnlyList<AccountItem> Items);

/// <param name="BalanceMinor">Sum of every recorded transaction, in minor units of <paramref name="Currency"/>.</param>
public sealed record AccountItem(Guid Id, string Name, string Type, string Currency, long BalanceMinor);
