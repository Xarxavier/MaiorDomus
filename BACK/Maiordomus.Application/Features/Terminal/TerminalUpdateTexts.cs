using Maiordomus.Application.Common.Workspace;

namespace Maiordomus.Application.Features.Terminal;

/// <summary>
/// The chat texts about a terminal update the user confirmed (<c>terminal_update</c>). Everything shown is a fixed text, the
/// machine name (checked when its agent connected) and versions that passed <see cref="BridgeRules.IsValidVersion"/>: nothing
/// a terminal reports reaches the chat as free text.
/// </summary>
public static class TerminalUpdateTexts
{
    /// <summary>The terminal's answer to the update request, or why there was none.</summary>
    public static string Result(string machine, BridgeCommandResult result, Func<BridgeCommandResult, string> reason)
    {
        if (!result.Ok)
        {
            return result.Error switch
            {
                "update_unsupported" => $"❌ The terminal on {machine} is too old to be updated from chat: update it once by hand on that PC.",
                "update_check_failed" => $"❌ The terminal on {machine} could not check for updates; its window shows why.",
                "install_unavailable" => $"❌ The terminal on {machine} could not start the install; its window shows why.",
                "internal" => $"❌ The terminal on {machine} did not start the update; nothing changed. It is safe to try again later.",
                "timeout" or "bridge_unavailable" when result.Outcome == BridgeCommandOutcome.Sent =>
                    $"⏳ The terminal on {machine} did not answer in time; it may be updating. I'll tell you if it comes back on a new version.",
                _ => $"❌ Could not update the terminal on {machine}: {reason(result)}.",
            };
        }

        return result.Update switch
        {
            { Status: BridgeUpdate.Installing, AutoRestart: true } u =>
                $"🔄 Updating the terminal on {machine}{Versions(u.From, u.To)}; it restarts and resumes its sessions. I'll tell you when it is back.",
            { Status: BridgeUpdate.Installing } u =>
                $"📦 Installed the terminal update on {machine}{Versions(u.From, u.To)}. The terminal waits for you to confirm its restart on that PC, "
                + "because processes are running in it.",
            { Status: BridgeUpdate.UpToDate } u =>
                $"✅ The terminal on {machine} is already up to date{(u.Version is null ? "." : $" ({u.Version}).")}",
            { Status: BridgeUpdate.InProgress } u =>
                $"⏳ An update of the terminal on {machine}{(u.To is null ? string.Empty : $" to {u.To}")} is already under way "
                + "(installing, or waiting for its restart on that PC).",
            _ => $"❌ Could not update the terminal on {machine}: the terminal gave an answer I do not understand.",
        };
    }

    /// <summary>The confirmed terminal instance was gone when the update was to run; nothing was done.</summary>
    public static string TargetChanged(string machine, bool askedAgain) => askedAgain
        ? $"🔁 The terminal on {machine} changed since you confirmed (another window, or it restarted), so nothing was done. "
            + "I sent you a new confirmation for the one you are on now."
        : $"❌ The terminal on {machine} changed since you confirmed (another window, or it restarted), so nothing was done. Ask again to update it.";

    /// <summary>What the agent saw after an update started.</summary>
    public static string Finished(BridgeTerminalUpdated update) => update.Status switch
    {
        BridgeTerminalUpdated.Updated => $"✅ The terminal on {update.Machine} was updated{(update.Version is null ? "." : $" to {update.Version}.")}",
        BridgeTerminalUpdated.SameVersion =>
            $"⚠️ The terminal on {update.Machine} restarted but is still on {update.Version ?? "its old version"}; the update may have failed "
            + "(the terminal window shows why).",
        BridgeTerminalUpdated.NotReturned =>
            $"⚠️ The terminal on {update.Machine} closed for its update and has not come back yet: it may still be installing, or the install "
            + "failed. The terminal window shows which.",
        _ => $"⚠️ The terminal on {update.Machine} has not restarted since its update started: it may be waiting for your confirmation on that PC, "
            + "or the install failed. The terminal window shows which.",
    };

    private static string Versions(string? from, string? to) => (from, to) switch
    {
        ({ } f, { } t) => $" from {f} to {t}",
        (null, { } t) => $" to {t}",
        _ => string.Empty,
    };
}
