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
    public void A_tab_with_cwd_and_project_carries_both()
    {
        var json = FrameSerializer.Serialize(new BridgeTabsFrame("desk", 1,
            [new TerminalTab("1-1", "api", "idle", false, true, null, "/work/api", "github.com/owner/repo")]));

        Assert.Equal(
            """{"type":"bridge_tabs","machine":"desk","bridges":1,"tabs":[{"tabId":"1-1","title":"api","focused":false,"remote":true,"claude":{"state":"idle"},"cwd":"/work/api","project":"github.com/owner/repo"}]}""",
            json);
    }

    [Fact]
    public void A_tab_without_project_omits_it_and_a_tab_without_cwd_serializes_as_before()
    {
        var json = FrameSerializer.Serialize(new BridgeTabsFrame("desk", 1,
            [new TerminalTab("1-1", "api", "idle", false, true, null, "/work/api"), new TerminalTab("1-2", "web", "none", false, false, null)]));

        Assert.Equal(
            """{"type":"bridge_tabs","machine":"desk","bridges":1,"tabs":[{"tabId":"1-1","title":"api","focused":false,"remote":true,"claude":{"state":"idle"},"cwd":"/work/api"},{"tabId":"1-2","title":"web","focused":false,"remote":false,"claude":{"state":"none"}}]}""",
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

    [Fact]
    public void A_turn_prompt_serializes_only_its_present_fields()
    {
        Assert.Equal(
            """{"type":"bridge_turn_finished","machine":"desk","tabId":"1-1","title":"api","durationMs":5,"text":"done","prompt":"<b>hi</b>","promptSource":"terminal","promptTruncated":true,"deliveryId":"d-1"}""",
            FrameSerializer.Serialize(new BridgeTurnFinishedFrame("desk", "1-1", "api", 5, "done", new TurnPrompt("<b>hi</b>", true, "terminal", "d-1"))));
        Assert.Equal(
            """{"type":"bridge_turn_finished","machine":"desk","tabId":"1-1","title":"api","durationMs":5,"text":"done","prompt":"hi","promptSource":"bridge"}""",
            FrameSerializer.Serialize(new BridgeTurnFinishedFrame("desk", "1-1", "api", 5, "done", new TurnPrompt("hi", false, "bridge", null))));
    }

    [Fact]
    public void Send_dropped_and_a_delivery_id_tab_serialize_as_the_contract()
    {
        Assert.Equal(
            """{"type":"bridge_send_dropped","machine":"desk","tabId":"1-1","title":"api","deliveryId":"d-1"}""",
            FrameSerializer.Serialize(new BridgeSendDroppedFrame("desk", "1-1", "api", "d-1")));
        Assert.Equal(
            """{"type":"bridge_send_dropped","machine":"desk","tabId":"1-1","title":"api"}""",
            FrameSerializer.Serialize(new BridgeSendDroppedFrame("desk", "1-1", "api", null)));
        Assert.Equal(
            """{"type":"bridge_tabs","machine":"desk","bridges":1,"tabs":[{"tabId":"1-1","title":"api","focused":false,"remote":true,"claude":{"state":"idle"},"deliveryIds":true}]}""",
            FrameSerializer.Serialize(new BridgeTabsFrame("desk", 1, [new TerminalTab("1-1", "api", "idle", false, true, null, DeliveryIds: true)])));
    }

    [Fact]
    public void Bridge_send_text_reads_its_optional_delivery_id()
    {
        var with = Assert.IsType<BridgeCommandFrame>(FrameSerializer.Deserialize("""{"type":"bridge_send_text","id":"c-1","tabId":"1-1","text":"hi","deliveryId":"d-1"}"""));
        var without = Assert.IsType<BridgeCommandFrame>(FrameSerializer.Deserialize("""{"type":"bridge_send_text","id":"c-1","tabId":"1-1","text":"hi"}"""));

        Assert.Equal("d-1", with.DeliveryId);
        Assert.Null(without.DeliveryId);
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

    [Fact]
    public void Open_tab_and_workspace_commands_deserialize()
    {
        Assert.Equal(
            new BridgeCommandFrame("c-2", BridgeCommandKind.OpenTab, string.Empty, "/init\nbrief", null, "/work/rocket", "rocket", Claude: true),
            FrameSerializer.Deserialize("""{"type":"bridge_open_tab","id":"c-2","cwd":"/work/rocket","title":"rocket","claude":true,"prompt":"/init\nbrief"}"""));
        Assert.Equal(
            new WorkspaceCommandFrame("c-3", WorkspaceCommandKind.Resolve, "https://github.com/acme/rocket"),
            FrameSerializer.Deserialize("""{"type":"workspace_resolve","id":"c-3","url":"https://github.com/acme/rocket"}"""));
        Assert.Equal(
            new WorkspaceCommandFrame("c-4", WorkspaceCommandKind.Clone, "https://github.com/acme/rocket"),
            FrameSerializer.Deserialize("""{"type":"workspace_clone","id":"c-4","url":"https://github.com/acme/rocket"}"""));
        Assert.Null(FrameSerializer.Deserialize("""{"type":"bridge_open_tab","id":"c-2"}"""));
        Assert.Null(FrameSerializer.Deserialize("""{"type":"workspace_clone","id":"c-4"}"""));
    }

    [Fact]
    public void Results_carry_their_details_and_tabs_their_working_directory()
    {
        Assert.Equal(
            """{"type":"bridge_result","id":"c-1","ok":false,"error":"repo_exists","result":{"path":"/work/rocket"}}""",
            FrameSerializer.Serialize(new BridgeResultFrame("c-1", false, "repo_exists", "/work/rocket")));
        Assert.Equal(
            """{"type":"bridge_result","id":"c-1","ok":true,"result":{"path":"/work/rocket","exists":false}}""",
            FrameSerializer.Serialize(new BridgeResultFrame("c-1", true, null, "/work/rocket", Exists: false)));
        Assert.Equal(
            """{"type":"bridge_result","id":"c-1","ok":true,"result":{"tabId":"9-1"}}""",
            FrameSerializer.Serialize(new BridgeResultFrame("c-1", true, null, TabId: "9-1")));
        Assert.Contains(
            "\"cwd\":\"/work/api\"",
            FrameSerializer.Serialize(new BridgeTabsFrame("desk", 1, [new TerminalTab("1-1", "api", "idle", false, true, null, "/work/api")])));
    }

    [Fact]
    public void Install_update_and_update_target_deserialize_without_a_tab()
    {
        Assert.Equal(
            new BridgeCommandFrame("c-5", BridgeCommandKind.InstallUpdate, string.Empty, null, null, Instance: "4242"),
            FrameSerializer.Deserialize("""{"type":"bridge_install_update","id":"c-5","instance":"4242"}"""));
        Assert.Equal(
            new BridgeCommandFrame("c-6", BridgeCommandKind.UpdateTarget, string.Empty, null, null),
            FrameSerializer.Deserialize("""{"type":"bridge_update_target","id":"c-6"}"""));
        Assert.Null(FrameSerializer.Deserialize("""{"type":"bridge_install_update"}"""));
        Assert.Null(FrameSerializer.Deserialize("""{"type":"bridge_update_target"}"""));
    }

    [Fact]
    public void Update_results_and_notices_serialize_as_the_contract()
    {
        Assert.Equal(
            """{"type":"bridge_result","id":"c-5","ok":true,"result":{"status":"installing","from":"1.11.1","to":"1.12.0","restart":"auto"}}""",
            FrameSerializer.Serialize(new BridgeResultFrame("c-5", true, null, Update: new TerminalUpdateResult("installing", "1.11.1", "1.12.0", null, "auto"))));
        Assert.Equal(
            """{"type":"bridge_result","id":"c-5","ok":true,"result":{"status":"up_to_date","version":"1.11.1"}}""",
            FrameSerializer.Serialize(new BridgeResultFrame("c-5", true, null, Update: new TerminalUpdateResult("up_to_date", Version: "1.11.1"))));
        Assert.Equal(
            """{"type":"bridge_result","id":"c-6","ok":true,"result":{"instance":"4242","app":"term","version":"1.11.1","focused":true}}""",
            FrameSerializer.Serialize(new BridgeResultFrame("c-6", true, null, Target: new TerminalUpdateTarget("4242", "term", "1.11.1", true))));
        Assert.Equal(
            """{"type":"bridge_terminal_update","machine":"desk","instance":"4242","status":"updated","version":"1.12.0"}""",
            FrameSerializer.Serialize(new BridgeTerminalUpdateFrame("desk", "4242", BridgeTerminalUpdateFrame.Updated, "1.12.0")));
        Assert.Equal(
            """{"type":"bridge_terminal_update","machine":"desk","instance":"4242","status":"not_returned"}""",
            FrameSerializer.Serialize(new BridgeTerminalUpdateFrame("desk", "4242", BridgeTerminalUpdateFrame.NotReturned, null)));
    }
}
