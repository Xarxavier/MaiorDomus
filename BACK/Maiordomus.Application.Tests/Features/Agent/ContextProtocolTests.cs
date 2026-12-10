using System.Text.Json;
using Maiordomus.Host.Agents;

namespace Maiordomus.Application.Tests.Features.Agent;

/// <summary>The <c>context</c> capability: new prompt fields only when given, so agents 0.6.x see the frame as before.</summary>
public class ContextProtocolTests
{
    private static readonly Guid Id = Guid.Parse("0193a000-0000-7000-8000-000000000001");
    private static readonly Guid Conversation = Guid.Parse("0193a000-0000-7000-8000-000000000002");

    [Fact]
    public void A_prompt_without_context_fields_is_byte_identical_to_the_frame_older_agents_know()
    {
        var json = AgentProtocol.Prompt(Id, Conversation, "hi", "s-1");

        Assert.Equal($$"""{"type":"prompt","id":"{{Id}}","conversationId":"{{Conversation}}","text":"hi","sessionId":"s-1"}""", json);
    }

    [Fact]
    public void Context_catch_up_and_summary_due_are_added_only_when_set()
    {
        var full = JsonDocument.Parse(AgentProtocol.Prompt(Id, Conversation, "hi", null, false, "<ctx>", "<cu>", summaryDue: true)).RootElement;

        Assert.Equal("<ctx>", full.GetProperty("context").GetString());
        Assert.Equal("<cu>", full.GetProperty("catchUp").GetString());
        Assert.True(full.GetProperty("summaryDue").GetBoolean());
    }

    [Fact]
    public void Hello_and_the_upgrade_header_accept_only_known_capabilities()
    {
        var hello = Assert.IsType<AgentHelloFrame>(AgentProtocol.Parse("""{"type":"hello","capabilities":["context","admin","context"]}"""));

        Assert.Equal([AgentProtocol.ContextCapability], hello.Capabilities);
        Assert.Equal([AgentProtocol.CancelCapability, AgentProtocol.ContextCapability], AgentProtocol.ParseCapabilitiesHeader(" cancel ,admin,context,cancel"));
        Assert.Equal([AgentProtocol.ContextCapability, AgentProtocol.TerminalUpdateCapability], AgentProtocol.ParseCapabilitiesHeader("context,terminal_update"));
        Assert.Empty(AgentProtocol.ParseCapabilitiesHeader(null));
        Assert.Empty(AgentProtocol.ParseCapabilitiesHeader(string.Join(',', Enumerable.Repeat("x", 100)) + ",context"));
    }
}
