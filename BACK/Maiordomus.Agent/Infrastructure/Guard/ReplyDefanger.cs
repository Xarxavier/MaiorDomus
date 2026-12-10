using Maiordomus.Shared;

namespace Maiordomus.Agent.Infrastructure.Guard;

/// <summary>
/// Makes a reply from a tainted run safe to deliver: nothing in it can become a clickable link or a link preview (which the
/// chat app fetches on its own, leaking whatever an attacker put in the URL), and the user is told why. The defanging itself
/// is <see cref="LinkDefanger"/>, shared with the server's Telegram adapter.
/// </summary>
internal static class ReplyDefanger
{
    /// <summary>Shared with the server, which recognizes replies stored with it (<see cref="TaintedReplyWarning"/>).</summary>
    public const string Warning = TaintedReplyWarning.Text;

    public static string Prepare(string reply) => Warning + "\n\n" + Defang(reply);

    public static string Defang(string text) => LinkDefanger.Defang(text);
}
