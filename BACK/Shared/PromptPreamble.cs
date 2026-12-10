// Shared source, compiled into the server (which writes the context blocks whose header names the label) and into the agent
// (which joins a block, the label and the user's message into the prompt). One copy keeps the two from drifting apart.
namespace Maiordomus.Shared;

/// <summary>The fixed text around the user's message when the agent puts the server's conversation context in front of it.</summary>
internal static class PromptPreamble
{
    /// <summary>Introduces the user's message after a context or catch-up block; the block's header says only this text is the user now.</summary>
    public const string CurrentMessageLabel = "Current message:";

    /// <summary>Appended after the user's message when the server says the conversation summary is due.</summary>
    public const string SummaryDueLine =
        "(Maiordomus: the conversation summary is out of date. After answering, call conversation_summary_save.)";

    /// <summary>The prompt Claude gets: the block (if any), the label and the user's text, then the summary line (if due).</summary>
    public static string Compose(string? block, string text, bool summaryDue)
    {
        var prompt = block is null ? text : $"{block}\n\n{CurrentMessageLabel}\n{text}";
        return summaryDue ? $"{prompt}\n\n{SummaryDueLine}" : prompt;
    }
}
