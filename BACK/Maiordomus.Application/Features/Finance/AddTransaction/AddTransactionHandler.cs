using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Finance.AddTransaction;

public sealed class AddTransactionHandler(IMaiordomusDb db, TimeProvider time) : IAddTransactionHandler
{
    public const int MaxDescriptionLength = 500;

    public async Task<AddTransactionResponse> ExecuteAsync(CancellationToken ct, AddTransactionRequest request)
    {
        if (request.AmountMinor == 0)
        {
            throw new BusinessException(ErrorCodes.FinanceAmountInvalid);
        }

        var currency = FinanceRules.Currency(request.Currency);
        var category = FinanceRules.Category(request.Category);
        var description = request.Description?.Trim();
        if (string.IsNullOrEmpty(description))
        {
            description = null;
        }
        else if (description.Length > MaxDescriptionLength)
        {
            throw new BusinessException(ErrorCodes.FinanceDescriptionTooLong);
        }

        var account = await db.Set<FinanceAccount>()
            .SingleOrDefaultAsync(a => a.Id == request.AccountId && a.UserId == request.UserId, ct)
            ?? throw new NotFoundException(ErrorCodes.FinanceAccountNotFound);

        if (account.Currency != currency)
        {
            throw new BusinessException(ErrorCodes.CurrencyMismatch);
        }

        var now = time.GetUtcNow();
        var transaction = new FinanceTransaction
        {
            Id = Guid.CreateVersion7(now),
            UserId = request.UserId,
            AccountId = account.Id,
            AmountMinor = request.AmountMinor,
            Currency = currency,
            Category = category,
            Description = description,
            OccurredOn = request.OccurredOn ?? DateOnly.FromDateTime(now.UtcDateTime),
            CreatedAt = now
        };
        db.Set<FinanceTransaction>().Add(transaction);
        await db.SaveChangesAsync(ct);

        return new AddTransactionResponse(
            transaction.Id, account.Id, account.Name, transaction.AmountMinor, transaction.Currency,
            transaction.Category, transaction.Description, transaction.OccurredOn);
    }
}
