using System.Reflection;
using Maiordomus.Shared;
using ModelContextProtocol.Server;

namespace Maiordomus.Application.Tests.Features.Mcp;

/// <summary>
/// The agent lets only <see cref="ReadOnlyMcpTools.Names"/> through once email has entered a conversation. That list is
/// compiled into the agent and into this test from one shared file; here it is tied to what the server really serves.
/// </summary>
public class ReadOnlyToolCatalogTests
{
    private static readonly IReadOnlyDictionary<string, bool> Catalog = typeof(Program).Assembly.GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
        .OfType<McpServerToolAttribute>()
        .ToDictionary(a => a.Name!, a => a.ReadOnly);

    [Fact]
    public void The_catalog_is_found()
    {
        Assert.True(Catalog.Count >= 20, $"only {Catalog.Count} tools found");
    }

    [Fact]
    public void Every_allowlisted_name_is_a_server_tool_annotated_read_only()
    {
        foreach (var name in ReadOnlyMcpTools.Names)
        {
            Assert.True(Catalog.TryGetValue(name, out var readOnly), $"{name} is not a server MCP tool");
            Assert.True(readOnly, $"{name} is allowlisted but not annotated ReadOnly");
        }
    }

    [Fact]
    public void No_tool_outside_the_allowlist_is_annotated_read_only()
    {
        var unlisted = Catalog.Where(t => t.Value && !ReadOnlyMcpTools.Names.Contains(t.Key)).Select(t => t.Key).ToList();

        Assert.True(unlisted.Count == 0,
            $"Annotated ReadOnly but not allowlisted for tainted runs: {string.Join(", ", unlisted)}. Add them to Shared/ReadOnlyMcpTools.cs if they really only read.");
    }

    [Fact]
    public void The_history_tools_are_read_only_and_the_summary_save_is_not()
    {
        Assert.True(Catalog["conversation_history"]);
        Assert.True(Catalog["conversation_search"]);
        // A tainted run must never write the summary every fresh session receives.
        Assert.False(Catalog["conversation_summary_save"]);
        Assert.DoesNotContain("conversation_summary_save", ReadOnlyMcpTools.Names);
    }
}
