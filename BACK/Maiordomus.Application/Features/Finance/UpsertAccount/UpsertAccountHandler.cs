using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Features.Finance.UpsertAccount;

public sealed class UpsertAccountHandler(IMaiordomusDb db, TimeProvider time) : IUpsertAccountHandler
{
    public const int MaxNameLength = 100;

    public async Task<UpsertAccountResponse> ExecuteAsync(CancellationToken ct, UpsertAccountRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new BusinessException(ErrorCodes.FinanceAccountNameRequired);
        }

        if (name.Length > MaxNameLength)
        {
            throw new BusinessException(ErrorCodes.FinanceAccountNameTooLong);
        }

        var type = FinanceRules.AccountType(request.Type);
        var currency = FinanceRules.Currency(request.Currency);
        var lowerName = name.ToLowerInvariant();
        var accounts = db.Set<FinanceAccount>();

        var sameName = await accounts
            .AsTracking()
            .FirstOrDefaultAsync(a => a.UserId == request.UserId && a.Name.ToLower() == lowerName, ct);

        FinanceAccount? account;
        if (request.Id is { } id)
        {
            account = await accounts
                .AsTracking()
                .SingleOrDefaultAsync(a => a.Id == id && a.UserId == request.UserId, ct)
                ?? throw new NotFoundException(ErrorCodes.FinanceAccountNotFound);
            if (sameName is not null && sameName.Id != account.Id)
            {
                throw new BusinessException(ErrorCodes.FinanceAccountNameTaken);
            }
        }
        else
        {
            account = sameName;
        }

        var now = time.GetUtcNow();
        var created = account is null;
        if (account is null)
        {
            account = new FinanceAccount { Id = Guid.CreateVersion7(now), UserId = request.UserId, CreatedAt = now };
            accounts.Add(account);
        }
        else if (account.Currency != currency
            && await db.Set<FinanceTransaction>().AnyAsync(t => t.AccountId == account.Id, ct))
        {
            throw new BusinessException(ErrorCodes.FinanceAccountCurrencyLocked);
        }

        account.Name = name;
        account.Type = type;
        account.Currency = currency;
        account.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        return new UpsertAccountResponse(account.Id, account.Name, account.Type, account.Currency, created);
    }
}
