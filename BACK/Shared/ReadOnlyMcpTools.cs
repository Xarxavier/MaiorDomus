// Shared source, compiled into the agent (its prompt-injection guard and local proxy) and into the server tests, which check
// that every name here is a server MCP tool annotated ReadOnly and that no other server tool is.
namespace Maiordomus.Shared;

/// <summary>
/// The server's MCP tools that only read the user's data. After email content enters a conversation the agent lets only these
/// (and its own read-only mail tools) through; everything else, including tools added later, is refused.
/// </summary>
internal static class ReadOnlyMcpTools
{
    /// <summary>The key of the server in the agent's MCP config: Claude sees its tools as <c>mcp__maiordomus__&lt;name&gt;</c>.</summary>
    public const string ServerKey = "maiordomus";

    public static readonly IReadOnlyList<string> Names =
    [
        "mem_search",
        "mem_get",
        "mem_context",
        "note_search",
        "reminder_list",
        "finance_account_list",
        "finance_transaction_query",
        "finance_budget_status",
        "terminal_tabs",
        "conversation_history",
        "conversation_search",
    ];
}
