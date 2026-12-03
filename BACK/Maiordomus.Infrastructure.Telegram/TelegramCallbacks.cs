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

    /// <summary>Confirm an action the user's Claude requested (clone, open a tab, type into one).</summary>
    ConfirmAction,

    /// <summary>Cancel such an action.</summary>
    CancelAction,

    /// <summary>Topic mode: open a project of a machine in its topic (the dashboard's project buttons).</summary>
    OpenProject,

    /// <summary>Topic mode: send a project's text to another of the user's machines.</summary>
    SwitchMachine,

    /// <summary>Confirm <c>/topics_reset</c> (its key in <see cref="TelegramCallbackData.ActionKey"/>).</summary>
    ResetTopics,

    /// <summary>Cancel <c>/topics_reset</c>.</summary>
    CancelResetTopics,

    /// <summary>Cancel a text waiting in the delivery outbox (its id in <see cref="TelegramCallbackData.DeliveryId"/>).</summary>
    CancelDelivery,

    /// <summary>Send again a text that needs the user (typed but not submitted, or unconfirmed).</summary>
    ResendDelivery,
}

/// <param name="MachineKey">Short key of a machine name (<see cref="TelegramCallbacks.Key"/>), never the name itself.</param>
/// <param name="ActionKey">Key of a pending terminal action (12 lowercase hex characters), resolved among the pressing user's own.</param>
/// <param name="ProjectKey">Short key of a project key, resolved among the pressing user's own tabs and topics.</param>
/// <param name="DeliveryId">A delivery of the outbox, resolved among the pressing user's own.</param>
public sealed record TelegramCallbackData(
    TelegramCallbackAction Action, string? MachineKey = null, string? TabKey = null, string? Choice = null, string? ActionKey = null, string? ProjectKey = null,
    Guid? DeliveryId = null);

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

    public static string ConfirmAction(string actionKey) => $"ok:{actionKey}";

    public static string CancelAction(string actionKey) => $"no:{actionKey}";

    public static string OpenProject(string machine, string projectKey) => $"p:{Key(machine)}:{Key(projectKey)}";

    public static string SwitchMachine(string projectKey, string machine) => $"s:{Key(projectKey)}:{Key(machine)}";

    /// <summary>The <c>/topics_reset</c> buttons; the key is the one <c>TelegramTopics.RequestReset</c> issued (12 hex characters).</summary>
    public static string ResetTopics(string resetKey) => $"zr:{resetKey}";

    public static string CancelResetTopics(string resetKey) => $"zn:{resetKey}";

    /// <summary>The delivery buttons carry the delivery id (32 hex characters); it is looked up among the pressing user's own.</summary>
    public static string CancelDelivery(Guid deliveryId) => $"dx:{deliveryId:N}";

    public static string ResendDelivery(Guid deliveryId) => $"dr:{deliveryId:N}";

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
            ["ok", var k] when IsActionKey(k) => new TelegramCallbackData(TelegramCallbackAction.ConfirmAction, ActionKey: k),
            ["no", var k] when IsActionKey(k) => new TelegramCallbackData(TelegramCallbackAction.CancelAction, ActionKey: k),
            ["p", var m, var k] when IsKey(m) && IsKey(k) => new TelegramCallbackData(TelegramCallbackAction.OpenProject, m, ProjectKey: k),
            ["s", var k, var m] when IsKey(k) && IsKey(m) => new TelegramCallbackData(TelegramCallbackAction.SwitchMachine, m, ProjectKey: k),
            ["zr", var k] when IsActionKey(k) => new TelegramCallbackData(TelegramCallbackAction.ResetTopics, ActionKey: k),
            ["zn", var k] when IsActionKey(k) => new TelegramCallbackData(TelegramCallbackAction.CancelResetTopics, ActionKey: k),
            ["dx", var d] when IsDeliveryKey(d) => new TelegramCallbackData(TelegramCallbackAction.CancelDelivery, DeliveryId: Guid.ParseExact(d, "N")),
            ["dr", var d] when IsDeliveryKey(d) => new TelegramCallbackData(TelegramCallbackAction.ResendDelivery, DeliveryId: Guid.ParseExact(d, "N")),
            _ => null,
        };
    }

    private static bool IsDeliveryKey(string value) => value.Length == 32 && value.All(char.IsAsciiHexDigitLower);

    private static bool IsKey(string value) => value.Length == KeyLength && value.All(char.IsAsciiHexDigitLower);

    private static bool IsActionKey(string value) => value.Length == 12 && value.All(char.IsAsciiHexDigitLower);
}
