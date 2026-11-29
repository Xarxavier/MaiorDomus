using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Finance.SetBudget;

public sealed class SetBudgetHandler(IMaiordomusDb db, TimeProvider time) : ISetBudgetHandler
{
    public async Task<SetBudgetResponse> ExecuteAsync(CancellationToken ct, SetBudgetRequest request)
    {
        var category = FinanceRules.Category(request.Category);
        var currency = FinanceRules.Currency(request.Currency);
        if (request.LimitMinor <= 0)
        {
            throw new BusinessException(ErrorCodes.FinanceBudgetLimitInvalid);
        }

        var now = time.GetUtcNow();
        var budget = await db.Set<FinanceBudget>()
            .AsTracking()
            .SingleOrDefaultAsync(b => b.UserId == request.UserId && b.Category == category && b.Currency == currency, ct);
        var created = budget is null;
        if (budget is null)
        {
            budget = new FinanceBudget
            {
                Id = Guid.CreateVersion7(now),
                UserId = request.UserId,
                Category = category,
                Currency = currency,
                CreatedAt = now
            };
            db.Set<FinanceBudget>().Add(budget);
        }

        budget.LimitMinor = request.LimitMinor;
        budget.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        return new SetBudgetResponse(budget.Id, budget.Category, budget.Currency, budget.LimitMinor, created);
    }
}
