using Maiordomus.Application.Exceptions;

namespace Maiordomus.Application.Features.Finance;

/// <summary>
/// Normalization shared by every finance use case. Accounts, transactions and budgets must agree on
/// the exact spelling of a currency or category, otherwise totals and budget status silently miss rows.
/// </summary>
public static class FinanceRules
{
    public const int MaxCategoryLength = 50;

    public static readonly IReadOnlyList<string> AccountTypes = ["checking", "savings", "cash", "credit", "investment", "other"];

    /// <summary>Trimmed and uppercased; must be three ASCII letters (ISO 4217 shape, not a registry check).</summary>
    public static string Currency(string? value)
    {
        var currency = value?.Trim().ToUpperInvariant();
        if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterUpper))
        {
            throw new BusinessException(ErrorCodes.CurrencyInvalid);
        }

        return currency;
    }

    /// <summary>Trimmed and lowercased, so "Groceries" and "groceries " are one category.</summary>
    public static string Category(string? value)
    {
        var category = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(category))
        {
            throw new BusinessException(ErrorCodes.FinanceCategoryRequired);
        }

        if (category.Length > MaxCategoryLength)
        {
            throw new BusinessException(ErrorCodes.FinanceCategoryTooLong);
        }

        return category;
    }

    /// <summary>A filter is optional; when given it is normalized like a stored category.</summary>
    public static string? OptionalCategory(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : Category(value);

    public static string AccountType(string? value)
    {
        var type = value?.Trim().ToLowerInvariant();
        if (type is null || !AccountTypes.Contains(type))
        {
            throw new BusinessException(ErrorCodes.FinanceAccountTypeInvalid);
        }

        return type;
    }
}
