using Maiordomus.Shared;

namespace Maiordomus.Agent.Infrastructure.Guard;

/// <summary>
/// Makes a reply from a tainted run safe to deliver: nothing in it can become a clickable link or a link preview (which the
/// chat app fetches on its own, leaking whatever an attacker put in the URL), and the user is told why. The defanging itself
/// is <see cref="LinkDefanger"/>, shared with the server's Telegram adapter.
/// </summary>
internal static class ReplyDefanger
{
    public const string Warning =
        "\u26A0\uFE0F This answer includes email content. Links and addresses in it are disabled on purpose; do not open links or attachments from senders you do not trust.";

    public static string Prepare(string reply) => Warning + "\n\n" + Defang(reply);

    public static string Defang(string text) => LinkDefanger.Defang(text);
}
