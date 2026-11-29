using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Maiordomus.Infrastructure.Email;

/// <summary>
/// SMTP settings from the <c>Smtp:*</c> keys (SMTP_HOST, SMTP_PORT, SMTP_USER, SMTP_PASSWORD, SMTP_FROM).
/// Read by hand rather than bound: appsettings.json ships every key empty, and an empty port must mean
/// "default", not a binding error.
/// </summary>
public sealed record SmtpOptions
{
    public const string Section = "Smtp";
    public const int DefaultPort = 587;

    /// <summary>Port that speaks TLS from the first byte; every other port must upgrade with STARTTLS.</summary>
    public const int ImplicitTlsPort = 465;

    public string? Host { get; init; }
    public int Port { get; init; } = DefaultPort;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string From { get; init; } = string.Empty;

    public bool IsConfigured => Host is not null;

    public static SmtpOptions FromConfiguration(IConfiguration configuration)
    {
        var host = Read(configuration, "Smtp:Host");
        var user = Read(configuration, "Smtp:User");
        var from = Read(configuration, "Smtp:From") ?? user;
        if (host is not null && from is null)
        {
            throw new InvalidOperationException("SMTP_FROM (or SMTP_USER) is required when SMTP_HOST is set.");
        }

        return new SmtpOptions
        {
            Host = host,
            Port = ReadPort(Read(configuration, "Smtp:Port")),
            User = user,
            Password = configuration["Smtp:Password"],
            From = from ?? string.Empty
        };
    }

    private static int ReadPort(string? raw)
    {
        if (raw is null)
        {
            return DefaultPort;
        }

        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535
            ? port
            : throw new InvalidOperationException($"SMTP_PORT must be a number between 1 and 65535, but was '{raw}'.");
    }

    private static string? Read(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
