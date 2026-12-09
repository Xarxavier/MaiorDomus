using Maiordomus.Host;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Maiordomus.Application.Tests.Host;

public class ConfigHandlerTests
{
    private static IConfiguration Apply(Dictionary<string, string?> environment, Dictionary<string, string?>? existing = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(existing ?? []).Build();
        configuration.AddMaiordomusEnvironmentVariables(name => environment.GetValueOrDefault(name));
        return configuration;
    }

    [Fact]
    public void Composes_the_connection_string_from_DB_variables()
    {
        var configuration = Apply(new()
        {
            ["DB_HOST"] = "db.local",
            ["DB_PORT"] = "5433",
            ["DB_NAME"] = "maiordomus",
            ["DB_USER"] = "app",
            ["DB_PASSWORD"] = "p;a=ss"
        });

        var parsed = new NpgsqlConnectionStringBuilder(configuration[ConfigHandler.ConnectionStringKey]);

        Assert.Equal("db.local", parsed.Host);
        Assert.Equal(5433, parsed.Port);
        Assert.Equal("maiordomus", parsed.Database);
        Assert.Equal("app", parsed.Username);
        // Quoted by the builder: separators inside the password cannot break the string.
        Assert.Equal("p;a=ss", parsed.Password);
    }

    [Fact]
    public void Keeps_the_existing_connection_string_when_DB_HOST_is_unset()
    {
        var configuration = Apply([], new() { [ConfigHandler.ConnectionStringKey] = "Host=from-secrets" });

        Assert.Equal("Host=from-secrets", configuration[ConfigHandler.ConnectionStringKey]);
    }

    [Fact]
    public void Maps_DB_PROVIDER_onto_its_key()
    {
        var configuration = Apply(new() { ["DB_PROVIDER"] = "InMemory" });

        Assert.Equal("InMemory", configuration[ConfigHandler.DatabaseProviderKey]);
    }

    [Theory]
    [InlineData("ADMIN_EMAIL", "Auth:AdminEmail", "admin@example.com")]
    [InlineData("APP_PUBLIC_BASE_URL", "App:PublicBaseUrl", "https://maiordomus.example.com")]
    [InlineData("APP_REPOSITORY_URL", "App:RepositoryUrl", "https://github.com/OWNER/REPO.git")]
    [InlineData("SMTP_HOST", "Smtp:Host", "smtp.example.com")]
    [InlineData("SMTP_PORT", "Smtp:Port", "465")]
    [InlineData("SMTP_USER", "Smtp:User", "mailer@example.com")]
    [InlineData("SMTP_PASSWORD", "Smtp:Password", "s3cret")]
    [InlineData("SMTP_FROM", "Smtp:From", "noreply@example.com")]
    [InlineData("TELEGRAM_BOT_TOKEN", "Telegram:BotToken", "123456:test-bot-token")]
    [InlineData("TRANSCRIPTION_URL", "Transcription:Url", "http://127.0.0.1:5190")]
    [InlineData("TRANSCRIPTION_LANGUAGE", "Transcription:Language", "es")]
    [InlineData("TRANSCRIPTION_TIMEOUT_SECONDS", "Transcription:TimeoutSeconds", "120")]
    [InlineData("TRANSCRIPTION_TOKEN", "Transcription:Token", "test-token-0123456789abcdef0123456789")]
    [InlineData("TRANSCRIPTION_ALLOW_REMOTE", "Transcription:AllowRemote", "true")]
    [InlineData("TRANSCRIPTION_MAX_CONCURRENT", "Transcription:MaxConcurrent", "3")]
    [InlineData("TRANSCRIPTION_MAX_QUEUED", "Transcription:MaxQueued", "12")]
    [InlineData("TRANSCRIPTION_USER_LIMIT", "Transcription:UserLimit", "4")]
    public void Maps_auth_and_mail_variables_onto_their_keys(string variable, string key, string value)
    {
        var configuration = Apply(new() { [variable] = value }, new() { [key] = "" });

        Assert.Equal(value, configuration[key]);
    }

    [Fact]
    public void Unset_auth_and_mail_variables_keep_the_configured_values()
    {
        var configuration = Apply([], new() { ["Smtp:Host"] = "from-secrets" });

        Assert.Equal("from-secrets", configuration["Smtp:Host"]);
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("", false, false)]
    [InlineData("Postgres", false, false)]
    [InlineData("inmemory", true, true)]
    public void Resolves_the_database_provider(string? provider, bool isDevelopment, bool expected)
    {
        Assert.Equal(expected, ConfigHandler.UseInMemoryDatabase(provider, isDevelopment));
    }

    [Fact]
    public void Refuses_InMemory_outside_Development()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ConfigHandler.UseInMemoryDatabase("InMemory", false));

        Assert.Contains("Development only", error.Message);
    }

    [Fact]
    public void Refuses_an_unknown_provider()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ConfigHandler.UseInMemoryDatabase("Oracle", true));

        Assert.Contains("unknown", error.Message);
    }
}
