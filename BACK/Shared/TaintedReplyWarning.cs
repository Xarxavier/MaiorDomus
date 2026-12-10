// Shared source, compiled into the agent (which puts this warning in front of every reply of a tainted run) and into the
// server, its persistence adapter and its tests (which recognize such replies, e.g. ones an older server stored untainted).
// One copy keeps the text the agent writes and the text the server looks for from drifting apart.
namespace Maiordomus.Shared;

/// <summary>The fixed warning in front of every reply written by a Claude run that had email content in its context.</summary>
internal static class TaintedReplyWarning
{
    /// <summary>
    /// The first sentence of <see cref="Text"/>. Migration <c>0.0.14</c> marks stored replies starting with it as tainted; a
    /// test checks that the migration's literal is exactly this string.
    /// </summary>
    public const string Prefix = "⚠️ This answer includes email content.";

    public const string Text = Prefix + " Links and addresses in it are disabled on purpose; do not open links or attachments from senders you do not trust.";

    /// <summary>True when <paramref name="reply"/> was prepared as the reply of a tainted run.</summary>
    public static bool IsOn(string reply) => reply.StartsWith(Prefix, StringComparison.Ordinal);
}
