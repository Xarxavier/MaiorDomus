using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Tests.Protocol;

public class FrameSerializerTests
{
    [Fact]
    public void Hello_serializes_exactly_as_the_contract()
    {
        var json = FrameSerializer.Serialize(new HelloFrame("0.1.0", "2.1.0"));

        Assert.Equal("""{"type":"hello","agentVersion":"0.1.0","claudeVersion":"2.1.0"}""", json);
    }

    [Fact]
    public void Hello_announces_the_agents_capabilities_when_given()
    {
        var json = FrameSerializer.Serialize(new HelloFrame("0.1.0", "2.1.0", "desk", HelloFrame.AgentCapabilities));

        Assert.Equal("""{"type":"hello","agentVersion":"0.1.0","claudeVersion":"2.1.0","machine":"desk","capabilities":["cancel","progress","context","terminal_update"]}""", json);
    }

    [Fact]
    public void Progress_serializes_exactly_as_the_contract()
    {
        var json = FrameSerializer.Serialize(new ProgressFrame("p-1", "mcp__maiordomus__finance_list"));

        Assert.Equal("""{"type":"progress","id":"p-1","tool":"mcp__maiordomus__finance_list"}""", json);
    }

    [Fact]
    public void Cancel_deserializes_and_one_without_an_id_is_ignored()
    {
        Assert.Equal(new CancelFrame("p-1"), FrameSerializer.Deserialize("""{"type":"cancel","id":"p-1"}"""));
        Assert.Null(FrameSerializer.Deserialize("""{"type":"cancel"}"""));
        Assert.Null(FrameSerializer.Deserialize("""{"type":"cancel","id":7}"""));
    }

    [Theory]
    [InlineData("mem_search", true)]
    [InlineData("mcp__maiordomus__finance_list", true)]
    [InlineData("a.b:c-d_9", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("quote\"", false)]
    [InlineData("ñandú", false)]
    [InlineData("Bash\n", false)]
    public void Only_short_plain_tool_names_may_be_relayed_as_progress(string tool, bool valid)
    {
        Assert.Equal(valid, ProgressFrame.IsRelayableTool(tool));
    }

    [Fact]
    public void A_tool_name_longer_than_128_characters_is_not_relayed()
    {
        Assert.True(ProgressFrame.IsRelayableTool(new string('a', 128)));
        Assert.False(ProgressFrame.IsRelayableTool(new string('a', 129)));
    }

    [Fact]
    public void Reply_serializes_exactly_as_the_contract()
    {
        var json = FrameSerializer.Serialize(new ReplyFrame("p-1", "hi there", "s-1"));

        Assert.Equal("""{"type":"reply","id":"p-1","text":"hi there","sessionId":"s-1"}""", json);
    }

    [Fact]
    public void Tainted_reply_and_error_add_the_flag_and_clean_ones_stay_unchanged()
    {
        Assert.Equal("""{"type":"reply","id":"p-1","text":"hi","sessionId":"s-1","tainted":true}""",
            FrameSerializer.Serialize(new ReplyFrame("p-1", "hi", "s-1", Tainted: true)));
        Assert.Equal("""{"type":"error","id":"p-1","message":"msnAgentClaudeFailed","tainted":true}""",
            FrameSerializer.Serialize(new ErrorFrame("p-1", ErrorFrame.ClaudeFailed, Tainted: true)));
    }

    [Fact]
    public void A_cancelled_turn_is_an_error_with_its_own_stable_code()
    {
        Assert.Equal("""{"type":"error","id":"p-1","message":"msnAgentClaudeCancelled"}""",
            FrameSerializer.Serialize(new ErrorFrame("p-1", ErrorFrame.ClaudeCancelled)));
    }

    [Fact]
    public void A_prompt_carries_the_servers_session_taint_flag_when_present()
    {
        var tainted = FrameSerializer.Deserialize("""{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":"s","sessionTainted":true}""");
        var clean = FrameSerializer.Deserialize("""{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":"s"}""");
        var odd = FrameSerializer.Deserialize("""{"type":"prompt","id":"p","conversationId":"c","text":"t","sessionId":"s","sessionTainted":"yes"}""");

        Assert.True(Assert.IsType<PromptFrame>(tainted).SessionTainted);
        Assert.False(Assert.IsType<PromptFrame>(clean).SessionTainted);
        Assert.False(Assert.IsType<PromptFrame>(odd).SessionTainted);
    }

    [Fact]
    public void Error_serializes_exactly_as_the_contract()
    {
        var json = FrameSerializer.Serialize(new ErrorFrame("p-1", ErrorFrame.ClaudeFailed));

        Assert.Equal("""{"type":"error","id":"p-1","message":"msnAgentClaudeFailed"}""", json);
    }

    [Fact]
    public void Pong_serializes_exactly_as_the_contract()
    {
        Assert.Equal("""{"type":"pong"}""", FrameSerializer.Serialize(new PongFrame()));
    }

    [Fact]
    public void Non_ascii_text_is_not_escaped()
    {
        var json = FrameSerializer.Serialize(new ReplyFrame("p-1", "café <ok>", "s-1"));

        Assert.Equal("""{"type":"reply","id":"p-1","text":"café <ok>","sessionId":"s-1"}""", json);
    }

    [Fact]
    public void Prompt_with_session_deserializes()
    {
        var frame = FrameSerializer.Deserialize(
            """{ "type": "prompt", "id": "p-1", "conversationId": "c-1", "text": "hello", "sessionId": "s-1" }""");

        Assert.Equal(new PromptFrame("p-1", "c-1", "hello", "s-1"), frame);
    }

    [Fact]
    public void Prompt_with_null_session_deserializes_to_null_session()
    {
        var frame = FrameSerializer.Deserialize(
            """{"type":"prompt","id":"p-1","conversationId":"c-1","text":"hello","sessionId":null}""");

        Assert.Equal(new PromptFrame("p-1", "c-1", "hello", null), frame);
    }

    [Fact]
    public void Type_does_not_need_to_be_the_first_property()
    {
        var frame = FrameSerializer.Deserialize("""{"conversationId":"c-1","type":"reset"}""");

        Assert.Equal(new ResetFrame("c-1"), frame);
    }

    [Fact]
    public void Ping_deserializes()
    {
        Assert.Equal(new PingFrame(), FrameSerializer.Deserialize("""{"type":"ping"}"""));
    }

    [Theory]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"id":"x"}""")]
    [InlineData("not json")]
    [InlineData("""{"type":"prompt","id":"p-1"}""")]
    [InlineData("""{"type":"reset"}""")]
    [InlineData("[]")]
    public void Unknown_or_malformed_frames_deserialize_to_null(string json)
    {
        Assert.Null(FrameSerializer.Deserialize(json));
    }

    [Theory]
    [InlineData("""{"type":"work_enabled"}""", true)]
    [InlineData("""{"type":"work_disabled"}""", false)]
    public void Work_switch_frames_deserialize(string json, bool enabled)
    {
        Assert.Equal(new WorkStateFrame(enabled), FrameSerializer.Deserialize(json));
    }

    [Fact]
    public void Sleep_deserializes()
    {
        Assert.Equal(new SleepFrame(), FrameSerializer.Deserialize("""{"type":"sleep"}"""));
    }

    [Fact]
    public void Last_reply_request_deserializes_and_its_result_carries_the_text()
    {
        var command = FrameSerializer.Deserialize("""{"type":"bridge_last_reply","id":"c-1","tabId":"12-1"}""");
        var json = FrameSerializer.Serialize(new BridgeResultFrame("c-1", true, null, Text: "done"));

        Assert.Equal(new BridgeCommandFrame("c-1", BridgeCommandKind.LastReply, "12-1", null, null), command);
        Assert.Equal("""{"type":"bridge_result","id":"c-1","ok":true,"result":{"text":"done"}}""", json);
    }
}
