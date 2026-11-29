using Maiordomus.Application.Common.Security;

namespace Maiordomus.Application.Common.Options;

/// <summary>Sign-in settings, bound from the <c>Auth</c> configuration section.</summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>
    /// The bootstrap admin (<c>ADMIN_EMAIL</c>). This address can always request a code, even before any
    /// invitation exists, so a fresh install has a way in; it is admin on every sign-in.
    /// </summary>
    public string? AdminEmail { get; set; }

    public int CodeMinutes { get; set; } = 10;

    /// <summary>Wrong guesses allowed per code before it stops working.</summary>
    public int MaxCodeAttempts { get; set; } = 5;

    public int InvitationDays { get; set; } = 7;

    /// <summary>True when the already-normalized address is the bootstrap admin.</summary>
    public bool IsBootstrapAdmin(string normalizedEmail) =>
        EmailAddresses.TryNormalize(AdminEmail, out var admin) && admin == normalizedEmail;
}
