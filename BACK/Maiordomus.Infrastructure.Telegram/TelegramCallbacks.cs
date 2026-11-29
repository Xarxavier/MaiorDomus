using System.Security.Cryptography;
using System.Text;
using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Infrastructure.Telegram;

public enum TelegramCallbackAction
{
    SelectMachine,
    SelectTab,
    Work,
    Home,
    Clear,
    Refresh,

    /// <summary>Select a machine and tab together (the button under a finished turn).</summary>
    GoTo,

    /// <summary>Answer a waiting tab's prompt.</summary>
    Answer,
}

/// <param name="MachineKey">Short key of a machine name (<see cref="TelegramCallbacks.Key"/>), never the name itself.</param>
public sealed record TelegramCallbackData(TelegramCallbackAction Action, string? MachineKey = null, string? TabKey = null, string? Choice = null);

/// <summary>
/// Callback data of the bot's inline buttons. Telegram caps it at 64 bytes and the client can send
/// anything back, so buttons carry short keys (a hash prefix of the machine name or tab id) that the
/// server resolves against the pressing user's own machines and tabs: a forged or stale key simply
/// matches nothing, and no key can name another user's machine.
/// </summary>
public static class TelegramCallbacks
{
    public const int MaxDataBytes = 64;
    private const int KeyLength = 8;

    /// <summary>First 8 hex characters of the SHA-256 of the name: short, stable and opaque.</summary>
    public static string Key(string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..KeyLength];

    public static string SelectMachine(string machine) => $"m:{Key(machine)}";

    public static string SelectTab(string tabId) => $"t:{Key(tabId)}";

    public const string Work = "w";
    public const string Home = "h";
    public const string Clear = "c";
    public const string Refresh = "r";

    public static string GoTo(string machine, string tabId) => $"g:{Key(machine)}:{Key(tabId)}";

    public static string Answer(string machine, string tabId, string choice) => $"a:{Key(machine)}:{Key(tabId)}:{choice}";

    /// <summary>Null for anything the bot did not produce.</summary>
    public static TelegramCallbackData? Parse(string? data)
    {
        if (data is null || Encoding.UTF8.GetByteCount(data) > MaxDataBytes)
        {
            return null;
        }

        var parts = data.Split(':');
        return parts switch
        {
            ["w"] => new TelegramCallbackData(TelegramCallbackAction.Work),
            ["h"] => new TelegramCallbackData(TelegramCallbackAction.Home),
            ["c"] => new TelegramCallbackData(TelegramCallbackAction.Clear),
            ["r"] => new TelegramCallbackData(TelegramCallbackAction.Refresh),
            ["m", var m] when IsKey(m) => new TelegramCallbackData(TelegramCallbackAction.SelectMachine, m),
            ["t", var t] when IsKey(t) => new TelegramCallbackData(TelegramCallbackAction.SelectTab, TabKey: t),
            ["g", var m, var t] when IsKey(m) && IsKey(t) => new TelegramCallbackData(TelegramCallbackAction.GoTo, m, t),
            ["a", var m, var t, var c] when IsKey(m) && IsKey(t) && BridgeRules.IsValidChoice(c) =>
                new TelegramCallbackData(TelegramCallbackAction.Answer, m, t, c),
            _ => null,
        };
    }

    private static bool IsKey(string value) => value.Length == KeyLength && value.All(char.IsAsciiHexDigitLower);
}
