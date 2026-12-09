using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// How much voice-note work the server takes on, across every user, from the <c>Transcription:*</c> keys
/// (<c>TRANSCRIPTION_MAX_CONCURRENT</c>, <c>TRANSCRIPTION_MAX_QUEUED</c>, <c>TRANSCRIPTION_USER_LIMIT</c>). Empty keys mean
/// the defaults; a value out of range fails at startup.
/// </summary>
public sealed record TelegramVoiceNoteLimits
{
    public const string MaxConcurrentKey = "Transcription:MaxConcurrent";
    public const string MaxQueuedKey = "Transcription:MaxQueued";
    public const string UserLimitKey = "Transcription:UserLimit";

    /// <summary>The window of <see cref="NotesPerUser"/>.</summary>
    public static readonly TimeSpan UserWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Voice notes downloaded and transcribed at once, for all users together. Only these hold audio in memory; the
    /// others wait without it.
    /// </summary>
    public int MaxConcurrent { get; init; } = 2;

    /// <summary>Voice notes accepted and not done yet (waiting or in progress), for all users together; more are refused.</summary>
    public int MaxQueued { get; init; } = 10;

    /// <summary>Voice notes one chat may have accepted within <see cref="UserWindow"/>; more are refused.</summary>
    public int NotesPerUser { get; init; } = 6;

    public static TelegramVoiceNoteLimits FromConfiguration(IConfiguration configuration)
    {
        var defaults = new TelegramVoiceNoteLimits();
        var limits = new TelegramVoiceNoteLimits
        {
            MaxConcurrent = Read(configuration, MaxConcurrentKey, "TRANSCRIPTION_MAX_CONCURRENT", 1, 8) ?? defaults.MaxConcurrent,
            MaxQueued = Read(configuration, MaxQueuedKey, "TRANSCRIPTION_MAX_QUEUED", 1, 100) ?? defaults.MaxQueued,
            NotesPerUser = Read(configuration, UserLimitKey, "TRANSCRIPTION_USER_LIMIT", 1, 100) ?? defaults.NotesPerUser,
        };

        return limits.MaxQueued < limits.MaxConcurrent
            ? throw new InvalidOperationException("TRANSCRIPTION_MAX_QUEUED must be at least TRANSCRIPTION_MAX_CONCURRENT.")
            : limits;
    }

    private static int? Read(IConfiguration configuration, string key, string variable, int min, int max)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new InvalidOperationException($"{variable} must be a number between {min} and {max}, but was '{raw.Trim()}'.");
    }
}
