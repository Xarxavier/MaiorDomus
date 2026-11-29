using Maiordomus.Application.Features.Finance.AddTransaction;
using Maiordomus.Application.Features.Finance.BudgetStatus;
using Maiordomus.Application.Features.Finance.ListAccounts;
using Maiordomus.Application.Features.Finance.QueryTransactions;
using Maiordomus.Application.Features.Finance.SetBudget;
using Maiordomus.Application.Features.Finance.UpsertAccount;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Features.Finance;

public static class ServiceExtensions
{
    public static IServiceCollection AddFinanceFeature(this IServiceCollection services)
    {
        services.AddScoped<IUpsertAccountHandler, UpsertAccountHandler>();
        services.AddScoped<IListAccountsHandler, ListAccountsHandler>();
        services.AddScoped<IAddTransactionHandler, AddTransactionHandler>();
        services.AddScoped<IQueryTransactionsHandler, QueryTransactionsHandler>();
        services.AddScoped<ISetBudgetHandler, SetBudgetHandler>();
        services.AddScoped<IBudgetStatusHandler, BudgetStatusHandler>();
        return services;
    }
}
