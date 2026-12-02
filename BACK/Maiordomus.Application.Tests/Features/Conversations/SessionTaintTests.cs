using System.Text.Json;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.GetNextPendingPrompt;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.RecordAgentError;
using Maiordomus.Application.Features.Conversations.RecordAgentReply;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;

namespace Maiordomus.Application.Tests.Features.Conversations;

/// <summary>
/// The server's copy of the agent's mail taint: kept per conversation with the Claude session, sent back with every prompt
/// that resumes it, never cleared by a clean reply, and cleared only with the session (<c>/new</c>).
/// </summary>
public class SessionTaintTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private const string Telegram = ConversationChannels.Telegram;

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private int _messages;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A new message from Ana, handed to the agent; returns the prompt as the agent receives it.</summary>
    private async Task<PendingPrompt> PromptAsync(string text = "hi")
    {
        await new ReceiveInboundMessageHandler(_db.New(), _clock)
            .ExecuteAsync(Ct, new ReceiveInboundMessageRequest(Ana, Telegram, "100", $"100:{++_messages}", text));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        var next = await new GetNextPendingPromptHandler(_db.New(), _clock).ExecuteAsync(Ct, new GetNextPendingPromptRequest(Ana, false));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        return next.Prompt!;
    }

    private Task ReplyAsync(PendingPrompt prompt, string session, bool tainted) =>
        new RecordAgentReplyHandler(_db.New(), _clock).ExecuteAsync(Ct, new RecordAgentReplyRequest(Ana, prompt.Id, "answer", session, tainted));

    private async Task<Conversation> ConversationAsync() => Assert.Single(await _db.AllAsync<Conversation>());

    [Fact]
    public async Task A_tainted_reply_marks_the_session_and_the_next_prompt_carries_the_flag()
    {
        await ReplyAsync(await PromptAsync("check my mail"), "s-1", tainted: true);

        var next = await PromptAsync("ok, and then?");

        Assert.True((await ConversationAsync()).SessionTainted);
        Assert.Equal("s-1", next.SessionId);
        Assert.True(next.SessionTainted);
    }

    [Fact]
    public async Task A_clean_reply_on_the_same_session_never_clears_the_flag()
    {
        await ReplyAsync(await PromptAsync(), "s-1", tainted: true);

        await ReplyAsync(await PromptAsync(), "s-1", tainted: false);

        Assert.True((await ConversationAsync()).SessionTainted);
    }

    [Fact]
    public async Task A_reply_on_a_different_session_starts_from_that_replys_flag()
    {
        await ReplyAsync(await PromptAsync(), "s-1", tainted: true);

        await ReplyAsync(await PromptAsync(), "s-2", tainted: false);

        var conversation = await ConversationAsync();
        Assert.Equal("s-2", conversation.ClaudeSessionId);
        Assert.False(conversation.SessionTainted);
    }

    [Fact]
    public async Task A_failed_tainted_run_on_a_resumed_session_marks_it()
    {
        await ReplyAsync(await PromptAsync(), "s-1", tainted: false);
        var failing = await PromptAsync("read that long mail");

        await new RecordAgentErrorHandler(_db.New()).ExecuteAsync(Ct, new RecordAgentErrorRequest(Ana, failing.Id, Tainted: true));

        Assert.True((await ConversationAsync()).SessionTainted);
        Assert.True((await PromptAsync()).SessionTainted);
    }

    [Fact]
    public async Task New_clears_the_session_and_its_flag()
    {
        await ReplyAsync(await PromptAsync(), "s-1", tainted: true);

        await new ResetConversationHandler(_db.New(), _clock).ExecuteAsync(Ct, new ResetConversationRequest(Ana, Telegram));
        var next = await PromptAsync();

        Assert.False((await ConversationAsync()).SessionTainted);
        Assert.Null(next.SessionId);
        Assert.False(next.SessionTainted);
    }

    [Fact]
    public async Task A_late_tainted_reply_after_new_does_not_bring_the_flag_back()
    {
        var before = await PromptAsync();
        await new ResetConversationHandler(_db.New(), _clock).ExecuteAsync(Ct, new ResetConversationRequest(Ana, Telegram));

        await ReplyAsync(before, "s-old", tainted: true);

        var conversation = await ConversationAsync();
        Assert.Null(conversation.ClaudeSessionId);
        Assert.False(conversation.SessionTainted);
    }

    [Fact]
    public void The_protocol_carries_the_flags_only_when_set()
    {
        var id = Guid.NewGuid();
        var conversation = Guid.NewGuid();

        var tainted = JsonDocument.Parse(AgentProtocol.Prompt(id, conversation, "t", "s-1", sessionTainted: true)).RootElement;
        var clean = JsonDocument.Parse(AgentProtocol.Prompt(id, conversation, "t", "s-1")).RootElement;

        Assert.True(tainted.GetProperty("sessionTainted").GetBoolean());
        Assert.False(clean.TryGetProperty("sessionTainted", out _));
        Assert.True(Assert.IsType<AgentReplyFrame>(AgentProtocol.Parse($$"""{"type":"reply","id":"{{id}}","text":"x","sessionId":"s","tainted":true}""")).Tainted);
        Assert.False(Assert.IsType<AgentReplyFrame>(AgentProtocol.Parse($$"""{"type":"reply","id":"{{id}}","text":"x","sessionId":"s"}""")).Tainted);
        Assert.True(Assert.IsType<AgentErrorFrame>(AgentProtocol.Parse($$"""{"type":"error","id":"{{id}}","message":"m","tainted":true}""")).Tainted);
        Assert.False(Assert.IsType<AgentReplyFrame>(AgentProtocol.Parse($$"""{"type":"reply","id":"{{id}}","text":"x","tainted":"yes"}""")).Tainted);
    }
}
