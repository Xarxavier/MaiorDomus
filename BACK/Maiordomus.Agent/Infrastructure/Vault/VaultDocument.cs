using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Maiordomus.Agent.Infrastructure.Vault;

/// <summary>
/// The decrypted vault: what the user keeps secret from the server. Unknown top-level fields (written by a newer agent)
/// are kept and written back, so an older agent editing mail accounts never drops them.
/// </summary>
internal sealed class VaultDocument
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public int V { get; set; } = 1;

    public List<MailAccount> MailAccounts { get; set; } = [];

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    public static VaultDocument Empty() => new();

    public MailAccount? FindMailAccount(string name) =>
        MailAccounts.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));

    public byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    public static VaultDocument FromUtf8(byte[] utf8)
    {
        try
        {
            var document = JsonSerializer.Deserialize<VaultDocument>(utf8, JsonOptions) ?? throw new JsonException();
            document.MailAccounts ??= [];
            return document;
        }
        catch (JsonException)
        {
            throw new VaultException("The vault decrypted but its content is not valid.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }
    }
}

/// <summary>
/// One IMAP account. <see cref="Security"/> is <c>ssl</c> (TLS from the first byte, usually port 993) or
/// <c>starttls</c> (upgrade required, usually port 143); plain-text IMAP is not offered.
/// </summary>
internal sealed record MailAccount(string Name, string Host, int Port, string Security, string Username, string Password)
{
    /// <summary>The password never reaches a log line or an exception message through <c>ToString</c>.</summary>
    public override string ToString() => $"MailAccount {{ Name = {Name}, Host = {Host}, Port = {Port}, Username = {Username} }}";
}

internal static partial class MailAccounts
{
    public const string Ssl = "ssl";
    public const string StartTls = "starttls";
    public const int DefaultSslPort = 993;
    public const int DefaultStartTlsPort = 143;

    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    /// <summary>Why <paramref name="account"/> cannot be stored, or null when it can.</summary>
    public static string? Problem(MailAccount account)
    {
        if (!IsValidName(account.Name))
        {
            return "The account name must be 1-64 characters of A-Z a-z 0-9 . _ -";
        }

        if (string.IsNullOrEmpty(account.Host) || !HostRegex().IsMatch(account.Host))
        {
            return "The host must be a server name like imap.example.com.";
        }

        if (account.Port is < 1 or > 65535)
        {
            return "The port must be between 1 and 65535.";
        }

        if (account.Security is not (Ssl or StartTls))
        {
            return $"The security must be '{Ssl}' or '{StartTls}'.";
        }

        if (string.IsNullOrEmpty(account.Username) || account.Username.Length > 320 || account.Username.Any(char.IsControl))
        {
            return "The username must be 1-320 characters without control characters.";
        }

        if (string.IsNullOrEmpty(account.Password) || account.Password.Length > 1024 || account.Password.Any(char.IsControl))
        {
            return "The password must be 1-1024 characters without control characters.";
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$")]
    private static partial Regex HostRegex();
}
