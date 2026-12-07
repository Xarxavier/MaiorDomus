namespace Maiordomus.Application.Features.Conversations;

/// <summary>
/// What the chat shows while Claude uses a tool: a fixed label per kind of tool, never the tool's name (it comes
/// from the user's machine). MCP tools arrive as <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>; only the last
/// <c>__</c> segment decides, rows checked in order, except mail: "mail" anywhere in the name (a Gmail server's tools included).
/// </summary>
public static class AgentProgressLabels
{
    public const string Finance = "💰 Checking your finances…";
    public const string Memory = "🧠 Looking through memory…";
    public const string Notes = "📝 Working on your notes…";
    public const string Reminders = "⏰ Working on your reminders…";
    public const string Mail = "✉️ Reading your mail…";
    public const string Terminal = "💻 Working in the terminal…";
    public const string Other = "🔧 Working…";

    public static string For(string tool)
    {
        var separator = tool.LastIndexOf("__", StringComparison.Ordinal);
        var name = separator < 0 ? tool : tool[(separator + 2)..];
        return name switch
        {
            _ when name.StartsWith("finance_", StringComparison.Ordinal) => Finance,
            _ when name.StartsWith("mem_", StringComparison.Ordinal) => Memory,
            _ when name.StartsWith("note_", StringComparison.Ordinal) => Notes,
            _ when name.StartsWith("reminder_", StringComparison.Ordinal) => Reminders,
            _ when tool.Contains("mail", StringComparison.OrdinalIgnoreCase) => Mail,
            _ when name.StartsWith("terminal_", StringComparison.Ordinal) || name == "repo_clone" => Terminal,
            _ => Other,
        };
    }
}
