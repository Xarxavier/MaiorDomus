using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Tests.Protocol;

public class BridgeFrameSerializerTests
{
    [Fact]
    public void Hello_carries_the_machine_name_when_known()
    {
        Assert.Equal(
            """{"type":"hello","agentVersion":"0.2.0","claudeVersion":"2","machine":"desk"}""",
            FrameSerializer.Serialize(new HelloFrame("0.2.0", "2", "desk")));
    }

    [Fact]
    public void Bridge_tabs_serialize_as_the_contract()
    {
        var json = FrameSerializer.Serialize(new BridgeTabsFrame("desk", 1, [new TerminalTab("1-1", "api", "waiting", true, true, "Permission")]));

        Assert.Equal(
            """{"type":"bridge_tabs","machine":"desk","bridges":1,"tabs":[{"tabId":"1-1","title":"api","focused":true,"remote":true,"claude":{"state":"waiting","reason":"Permission"}}]}""",
            json);
    }

    [Fact]
    public void Turn_finished_needs_you_and_result_serialize_as_the_contract()
    {
        Assert.Equal(
            """{"type":"bridge_turn_finished","machine":"desk","tabId":"1-1","title":"api","durationMs":5,"text":"done"}""",
            FrameSerializer.Serialize(new BridgeTurnFinishedFrame("desk", "1-1", "api", 5, "done")));
        Assert.Equal(
            """{"type":"bridge_needs_you","machine":"desk","tabId":"1-1","title":"api","reason":"r","options":[{"choice":"1","label":"Yes"}]}""",
            FrameSerializer.Serialize(new BridgeNeedsYouFrame("desk", "1-1", "api", "r", [new BridgeOptionItem("1", "Yes")])));
        Assert.Equal("""{"type":"bridge_result","id":"c-1","ok":false,"error":"busy"}""", FrameSerializer.Serialize(new BridgeResultFrame("c-1", false, "busy")));
        Assert.Equal("""{"type":"bridge_result","id":"c-1","ok":true}""", FrameSerializer.Serialize(new BridgeResultFrame("c-1", true, null)));
    }

    [Theory]
    [InlineData("""{"type":"bridge_send_text","id":"c-1","tabId":"1-1","text":"hi"}""", nameof(BridgeCommandKind.SendText), "hi", null)]
    [InlineData("""{"type":"bridge_clear","id":"c-1","tabId":"1-1"}""", nameof(BridgeCommandKind.Clear), null, null)]
    [InlineData("""{"type":"bridge_answer","id":"c-1","tabId":"1-1","choice":"escape"}""", nameof(BridgeCommandKind.Answer), null, "escape")]
    [InlineData("""{"type":"bridge_focus","id":"c-1","tabId":"1-1"}""", nameof(BridgeCommandKind.Focus), null, null)]
    public void Bridge_commands_deserialize(string json, string kind, string? text, string? choice)
    {
        Assert.Equal(new BridgeCommandFrame("c-1", Enum.Parse<BridgeCommandKind>(kind), "1-1", text, choice), FrameSerializer.Deserialize(json));
    }

    [Theory]
    [InlineData("""{"type":"bridge_clear","tabId":"1-1"}""")]
    [InlineData("""{"type":"bridge_clear","id":"c-1"}""")]
    public void Bridge_commands_without_id_or_tab_are_dropped(string json)
    {
        Assert.Null(FrameSerializer.Deserialize(json));
    }
}
