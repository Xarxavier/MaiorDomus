namespace Maiordomus.Application.Common.Security;

/// <summary>Masks addresses for log output so recipients never appear in logs in clear.</summary>
public static class EmailMasking
{
    private const string Hidden = "***";

    /// <summary>First character of the local part, then <c>***</c>, then the domain.</summary>
    public static string Mask(string? email)
    {
        var value = email?.Trim();
        var at = value?.LastIndexOf('@') ?? -1;
        return value is null || at < 1 ? Hidden : $"{value[0]}{Hidden}{value[at..]}";
    }
}
