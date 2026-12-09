using Npgsql;

namespace Maiordomus.Host;

/// <summary>
/// Maps deployment environment variables onto the configuration keys the application reads.
/// Every value falls back to what configuration already provides, so local development
/// (user-secrets) works with no environment variables set. ASPNETCORE_URLS and
/// ASPNETCORE_ENVIRONMENT are read by ASP.NET Core itself.
/// </summary>
public static class ConfigHandler
{
    public const string ConnectionStringKey = "ConnectionStrings:Maiordomus";
    public const string DatabaseProviderKey = "Database:Provider";
    public const string DatabaseProviderVariable = "DB_PROVIDER";
    public const string InMemoryProvider = "InMemory";

    /// <summary>Variables copied one-to-one onto a configuration key when set.</summary>
    private static readonly (string Variable, string Key)[] Mappings =
    [
        // Development only: InMemory runs without Postgres (refused in any other environment).
        (DatabaseProviderVariable, DatabaseProviderKey),
        // Bootstrap admin: may always request a sign-in code and is admin on every sign-in.
        ("ADMIN_EMAIL", "Auth:AdminEmail"),
        ("APP_PUBLIC_BASE_URL", "App:PublicBaseUrl"),
        // Optional: repository whose marketplace the agent installer adds to Claude Code.
        ("APP_REPOSITORY_URL", "App:RepositoryUrl"),
        // Outgoing mail for sign-in codes; without SMTP_HOST, Development logs the code instead.
        ("SMTP_HOST", "Smtp:Host"),
        ("SMTP_PORT", "Smtp:Port"),
        ("SMTP_USER", "Smtp:User"),
        ("SMTP_PASSWORD", "Smtp:Password"),
        ("SMTP_FROM", "Smtp:From"),
        // The central Telegram bot; without it no bot runs and chat linking is unavailable.
        ("TELEGRAM_BOT_TOKEN", "Telegram:BotToken"),
        // Local speech-to-text service (infra/transcription) for Telegram voice notes; without the URL they are refused.
        ("TRANSCRIPTION_URL", "Transcription:Url"),
        ("TRANSCRIPTION_LANGUAGE", "Transcription:Language"),
        ("TRANSCRIPTION_TIMEOUT_SECONDS", "Transcription:TimeoutSeconds"),
        ("TRANSCRIPTION_TOKEN", "Transcription:Token"),
        ("TRANSCRIPTION_ALLOW_REMOTE", "Transcription:AllowRemote"),
        ("TRANSCRIPTION_MAX_CONCURRENT", "Transcription:MaxConcurrent"),
        ("TRANSCRIPTION_MAX_QUEUED", "Transcription:MaxQueued"),
        ("TRANSCRIPTION_USER_LIMIT", "Transcription:UserLimit")
    ];

    public static IConfiguration AddMaiordomusEnvironmentVariables(this IConfiguration configuration) =>
        configuration.AddMaiordomusEnvironmentVariables(Environment.GetEnvironmentVariable);

    /// <summary>
    /// Same mapping with the variable lookup injected, so tests never touch the process environment
    /// (which every test hosting the application would also see).
    /// </summary>
    public static IConfiguration AddMaiordomusEnvironmentVariables(
        this IConfiguration configuration,
        Func<string, string?> getEnvironmentVariable)
    {
        var connectionString = BuildPostgresConnectionString(
            host: getEnvironmentVariable("DB_HOST"),
            port: getEnvironmentVariable("DB_PORT"),
            database: getEnvironmentVariable("DB_NAME"),
            user: getEnvironmentVariable("DB_USER"),
            password: getEnvironmentVariable("DB_PASSWORD"));
        if (connectionString is not null)
        {
            configuration[ConnectionStringKey] = connectionString;
        }

        foreach (var (variable, key) in Mappings)
        {
            var value = getEnvironmentVariable(variable);
            if (value is not null)
            {
                configuration[key] = value;
            }
        }

        return configuration;
    }

    /// <summary>
    /// True when DB_PROVIDER=InMemory. Allowed in Development only: anywhere else it would silently
    /// serve process-local data, so startup fails instead.
    /// </summary>
    public static bool UseInMemoryDatabase(string? provider, bool isDevelopment)
    {
        if (string.IsNullOrWhiteSpace(provider) || provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!provider.Equals(InMemoryProvider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{DatabaseProviderVariable} '{provider}' is unknown: use Postgres (default) or InMemory.");
        }

        return isDevelopment
            ? true
            : throw new InvalidOperationException($"{DatabaseProviderVariable}=InMemory is allowed in Development only.");
    }

    /// <summary>
    /// Composes a Postgres connection string from its parts, or null when no host is given so the
    /// caller keeps the one already configured. The builder quotes every value, so a password
    /// containing ';' or '=' cannot break the string.
    /// </summary>
    private static string? BuildPostgresConnectionString(string? host, string? port, string? database, string? user, string? password)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Database = database,
            Username = user,
            Password = password
        };

        if (int.TryParse(port, out var portNumber))
        {
            builder.Port = portNumber;
        }

        return builder.ConnectionString;
    }
}
