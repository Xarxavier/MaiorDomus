using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Db;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Common.Options;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Conversations.ResetConversation;
using Maiordomus.Application.Features.Telegram.CreateLinkCode;
using Maiordomus.Application.Features.Telegram.LinkTelegramChat;
using Maiordomus.Application.Features.Telegram.ResolveTelegramChat;
using Maiordomus.Application.Features.Terminal;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Maiordomus.Application.Tests.Features.Telegram;

public class TelegramUpdateHandlerTests
{
    private const long AnaChat = 100;
    private const long Stranger = 999;
    private static readonly Guid Ana = Guid.NewGuid();

    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();
    private readonly FakeTelegramApi _telegram = new();
    private readonly FakeAgentRelay _relay = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TelegramWorkspace? _workspace;
    private TerminalActions? _terminal;

    private TelegramUpdateHandler Handler(string? publicBaseUrl = "https://maiordomus.example.com", TelegramChatChannel? replies = null,
        TelegramBackgroundWork? background = null) =>
        new(
            new ResolveTelegramChatHandler(_db.New()),
            new LinkTelegramChatHandler(_db.New(), _clock),
            new ReceiveInboundMessageHandler(_db.New(), _clock),
            new ResetConversationHandler(_db.New(), _clock),
            _relay,
            _telegram,
            _workspace ??= Workspace(_db, _clock, _telegram, _relay),
            _terminal ??= Terminal(_db, _clock, _telegram, _relay),
            Options.Create(new AppOptions { PublicBaseUrl = publicBaseUrl }),
            NullLogger<TelegramUpdateHandler>.Instance,
            replies: replies,
            background: background);

    /// <summary>The real workspace service over the test database, with the given fakes.</summary>
    public static TelegramWorkspace Workspace(TestDb db, TimeProvider clock, ITelegramApi telegram, IAgentRelay relay, TelegramBackgroundWork? background = null)
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton(clock);
        services.AddScoped<IMaiordomusDb>(_ => db.New());
        return new TelegramWorkspace(telegram, relay, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), clock,
            NullLogger<TelegramWorkspace>.Instance, background);
    }

    /// <summary>Scopes resolving the real application handlers over the test database.</summary>
    public static IServiceScopeFactory Scopes(TestDb db, TimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddMaiordomusApplication();
        services.AddSingleton(clock);
        services.AddScoped<IMaiordomusDb>(_ => db.New());
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    /// <summary>The real terminal actions over the test database, confirming and reporting through the given fake Telegram.</summary>
    public static TerminalActions Terminal(TestDb db, TimeProvider clock, ITelegramApi telegram, IAgentRelay relay)
    {
        var scopes = Scopes(db, clock);
        var notifier = new TelegramUserNotifier(scopes, new TelegramChatChannel(telegram, NullLogger<TelegramChatChannel>.Instance));
        return new TerminalActions(relay, new TelegramTerminalConfirmations(telegram, scopes), notifier, scopes, clock, NullLogger<TerminalActions>.Instance,
            new TerminalOutbox(relay, scopes, clock, NullLogger<TerminalOutbox>.Instance));
    }

    private Task Send(long chat, int messageId, string? text, string? publicBaseUrl = "https://maiordomus.example.com") =>
        Handler(publicBaseUrl).HandleAsync(new TelegramIncomingMessage(chat, messageId, text, IsPrivateChat: true), Ct);

    private Task SendFromGroup(long chat, int messageId, string? text) =>
        Handler().HandleAsync(new TelegramIncomingMessage(chat, messageId, text, IsPrivateChat: false), Ct);

    private async Task LinkAnaAsync()
    {
        var code = await new CreateLinkCodeHandler(_db.New(), new FixedSecrets(), _clock).ExecuteAsync(Ct, new CreateLinkCodeRequest(Ana));
        await Send(AnaChat, 1, $"/start {code.Code}");
        _telegram.Sent.Clear();
    }

    [Fact]
    public async Task Start_with_a_valid_code_links_the_chat_and_confirms()
    {
        var code = await new CreateLinkCodeHandler(_db.New(), new FixedSecrets(), _clock).ExecuteAsync(Ct, new CreateLinkCodeRequest(Ana));

        await Send(AnaChat, 1, $"/start {code.Code}");

        var link = Assert.Single(await _db.AllAsync<TelegramLink>());
        Assert.Equal(Ana, link.UserId);
        Assert.Equal(AnaChat, link.ChatId);
        var reply = Assert.Single(_telegram.Sent);
        Assert.Equal(AnaChat, reply.ChatId);
        Assert.Equal(TelegramBotTexts.Linked, reply.Text);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
    }

    [Fact]
    public async Task Start_with_a_bad_code_links_nothing_and_says_so()
    {
        await Send(Stranger, 1, "/start WRONG");

        Assert.Empty(await _db.AllAsync<TelegramLink>());
        var reply = Assert.Single(_telegram.Sent);
        Assert.Equal(TelegramBotTexts.InvalidLinkCode("https://maiordomus.example.com"), reply.Text);
    }

    [Theory]
    [InlineData("hello agent")]
    [InlineData("/new")]
    [InlineData("/status")]
    [InlineData("/start")]
    [InlineData(null)]
    public async Task An_unknown_chat_gets_one_short_reply_and_nothing_reaches_an_agent(string? text)
    {
        await Send(Stranger, 1, text);

        var reply = Assert.Single(_telegram.Sent);
        Assert.Equal(Stranger, reply.ChatId);
        Assert.Equal(TelegramBotTexts.NotLinked("https://maiordomus.example.com"), reply.Text);
        Assert.Contains("https://maiordomus.example.com", reply.Text);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
        Assert.Empty(await _db.AllAsync<Conversation>());
        Assert.Empty(_relay.Queued);
        Assert.Empty(_relay.Resets);
    }

    [Fact]
    public async Task Without_a_public_url_the_unknown_chat_reply_still_points_to_the_panel()
    {
        await Send(Stranger, 1, "hi", publicBaseUrl: null);

        Assert.Equal(TelegramBotTexts.NotLinked(null), Assert.Single(_telegram.Sent).Text);
    }

    [Fact]
    public async Task Text_from_a_linked_chat_is_queued_and_relayed_silently_when_the_agent_is_online()
    {
        await LinkAnaAsync();
        _relay.Online = true;

        await Send(AnaChat, 7, "what did I spend?");

        var message = Assert.Single(await _db.AllAsync<ConversationMessage>());
        Assert.Equal(Ana, message.UserId);
        Assert.Equal("what did I spend?", message.Text);
        Assert.Equal($"{AnaChat}:7", message.ChannelMessageId);
        Assert.Equal(ConversationMessageStatus.Pending, message.Status);
        var conversation = Assert.Single(await _db.AllAsync<Conversation>());
        Assert.Equal("telegram", conversation.Channel);
        Assert.Equal(AnaChat.ToString(), conversation.ExternalChatId);
        Assert.Equal([Ana], _relay.Queued);
        Assert.Empty(_telegram.Sent);
        Assert.Equal([(AnaChat, 7, TelegramUpdateHandler.ReceivedReaction)], _telegram.Reactions);
    }

    [Fact]
    public async Task A_failing_receipt_reaction_still_queues_the_message()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        _telegram.ReactionFailure = new InvalidOperationException("reactions disabled");

        await Send(AnaChat, 7, "hello");

        Assert.Equal(ConversationMessageStatus.Pending, Assert.Single(await _db.AllAsync<ConversationMessage>()).Status);
        Assert.Equal([Ana], _relay.Queued);
        Assert.Empty(_telegram.Sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_receipt_reaction_timing_out_still_wakes_the_agent_or_says_it_is_offline(bool online)
    {
        await LinkAnaAsync();
        _relay.Online = online;
        // An HTTP timeout surfaces as a cancellation while the caller's token is not cancelled.
        _telegram.ReactionFailure = new TaskCanceledException("timed out", new TimeoutException());

        await Send(AnaChat, 7, "hello");

        Assert.Equal([Ana], _relay.Queued);
        string[] expected = online ? [] : ["Your agent is offline; I'll deliver this when it reconnects."];
        Assert.Equal(expected, _telegram.Sent.Select(s => s.Text));
    }

    [Fact]
    public async Task A_receipt_reaction_failing_on_the_network_still_wakes_the_agent()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        _telegram.ReactionFailure = new HttpRequestException("connection reset");

        await Send(AnaChat, 7, "hello");

        Assert.Equal([Ana], _relay.Queued);
    }

    [Fact]
    public async Task The_agent_is_woken_before_the_receipt_reaction_is_sent()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        var reactionsWhenQueued = -1;
        _relay.OnQueued = () => reactionsWhenQueued = _telegram.Reactions.Count;

        await Send(AnaChat, 7, "hello");

        Assert.Equal(0, reactionsWhenQueued);
        Assert.Single(_telegram.Reactions);
    }

    [Fact]
    public void The_receipt_reaction_is_one_telegram_accepts()
    {
        Assert.Contains(TelegramUpdateHandler.ReceivedReaction, Maiordomus.Application.Features.Conversations.ReactToCurrentMessage.ReactionEmojis.Allowed);
    }

    [Fact]
    public async Task When_the_agent_is_offline_the_user_is_told_and_the_message_stays_pending()
    {
        await LinkAnaAsync();
        _relay.Online = false;

        await Send(AnaChat, 7, "hello");

        Assert.Equal("Your agent is offline; I'll deliver this when it reconnects.", Assert.Single(_telegram.Sent).Text);
        Assert.Equal(ConversationMessageStatus.Pending, Assert.Single(await _db.AllAsync<ConversationMessage>()).Status);
        Assert.Equal([(AnaChat, 7, TelegramUpdateHandler.ReceivedReaction)], _telegram.Reactions);
    }

    [Fact]
    public async Task A_redelivered_update_is_neither_stored_nor_relayed_twice()
    {
        await LinkAnaAsync();
        _relay.Online = true;

        await Send(AnaChat, 7, "hello");
        await Send(AnaChat, 7, "hello");

        Assert.Single(await _db.AllAsync<ConversationMessage>());
        Assert.Single(_relay.Queued);
        Assert.Single(_telegram.Reactions);
    }

    [Fact]
    public async Task A_message_behind_another_prompt_gets_one_queued_notice()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        await Send(AnaChat, 7, "first");
        Assert.Empty(_telegram.Sent);

        await Send(AnaChat, 8, "second");

        Assert.Equal([(AnaChat, TelegramBotTexts.Queued)], _telegram.Sent);
        Assert.Equal(2, _relay.Queued.Count);
        Assert.Equal(2, _telegram.Reactions.Count);
    }

    [Fact]
    public async Task The_queued_notice_goes_out_the_way_replies_do()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        var replies = new TelegramChatChannel(_telegram, NullLogger<TelegramChatChannel>.Instance);
        await Handler(replies: replies).HandleAsync(new TelegramIncomingMessage(AnaChat, 7, "first", IsPrivateChat: true), Ct);
        // A transient failure of the notice is retried like a reply.
        _telegram.SendFailures.Enqueue(new TelegramRateLimitedException(TimeSpan.Zero));
        var attempts = _telegram.SendAttempts;

        await Handler(replies: replies).HandleAsync(new TelegramIncomingMessage(AnaChat, 8, "second", IsPrivateChat: true), Ct);

        Assert.Equal([(AnaChat, TelegramBotTexts.Queued)], _telegram.Sent);
        Assert.Equal(attempts + 2, _telegram.SendAttempts);
    }

    [Fact]
    public async Task A_slow_queued_notice_never_holds_the_update_or_its_reaction()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        var background = new TelegramBackgroundWork();
        await Send(AnaChat, 7, "first");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _telegram.SendGate = gate;

        await Handler(background: background).HandleAsync(new TelegramIncomingMessage(AnaChat, 8, "second", IsPrivateChat: true), Ct)
            .WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(2, _telegram.Reactions.Count);
        Assert.Empty(_telegram.Sent);
        gate.SetResult();
        await background.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal([(AnaChat, TelegramBotTexts.Queued)], _telegram.Sent);
    }

    [Fact]
    public async Task A_redelivered_queued_message_gets_no_second_notice()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        await Send(AnaChat, 7, "first");
        await Send(AnaChat, 8, "second");

        await Send(AnaChat, 8, "second");

        Assert.Single(_telegram.Sent, s => s.Text == TelegramBotTexts.Queued);
    }

    [Fact]
    public async Task A_message_while_the_agent_is_offline_gets_only_the_offline_notice()
    {
        await LinkAnaAsync();
        _relay.Online = false;
        await Send(AnaChat, 7, "first");

        await Send(AnaChat, 8, "second");

        Assert.Equal([TelegramBotTexts.Offline, TelegramBotTexts.Offline], _telegram.Sent.Select(s => s.Text));
    }

    [Fact]
    public async Task A_failing_queued_notice_still_reacts_to_the_message()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        await Send(AnaChat, 7, "first");
        _telegram.SendFailures.Enqueue(new InvalidOperationException("blocked"));

        await Send(AnaChat, 8, "second");

        Assert.Equal(2, _telegram.Reactions.Count);
    }

    [Fact]
    public async Task New_resets_the_conversation_and_tells_the_agent()
    {
        await LinkAnaAsync();
        _relay.Online = true;
        await Send(AnaChat, 7, "hello");
        var conversation = Assert.Single(await _db.AllAsync<Conversation>());

        await Send(AnaChat, 8, "/new@MaiordomusBot");

        Assert.Equal(TelegramBotTexts.NewConversation, Assert.Single(_telegram.Sent).Text);
        Assert.Equal([(Ana, conversation.Id)], _relay.Resets);
        Assert.NotNull(Assert.Single(await _db.AllAsync<Conversation>()).ResetAt);
        Assert.Single(await _db.AllAsync<ConversationMessage>());
    }

    [Fact]
    public async Task New_before_any_conversation_only_confirms()
    {
        await LinkAnaAsync();

        await Send(AnaChat, 8, "/new");

        Assert.Equal(TelegramBotTexts.NewConversation, Assert.Single(_telegram.Sent).Text);
        Assert.Empty(_relay.Resets);
    }

    [Fact]
    public async Task Status_reports_the_agent_presence()
    {
        await LinkAnaAsync();
        var seen = new DateTimeOffset(2026, 1, 15, 9, 30, 0, TimeSpan.Zero);
        _relay.Presence = new AgentPresence(true, seen, "0.1.0");

        await Send(AnaChat, 8, "/status");
        _relay.Presence = new AgentPresence(false, seen, "0.1.0");
        await Send(AnaChat, 9, "/status");
        _relay.Presence = new AgentPresence(false, null, null);
        await Send(AnaChat, 10, "/status");

        Assert.Equal(
            [
                "Your agent is online (version 0.1.0). Last seen 2026-01-15 09:30 UTC.",
                "Your agent is offline. Last seen 2026-01-15 09:30 UTC.",
                "Your agent is offline. It has not connected since the server started."
            ],
            _telegram.Sent.Select(s => s.Text));
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
    }

    [Theory]
    [InlineData("/help")]
    [InlineData("/start")]
    [InlineData("/unknown")]
    public async Task Help_and_unknown_commands_list_the_commands_without_reaching_the_agent(string text)
    {
        await LinkAnaAsync();

        await Send(AnaChat, 8, text);

        Assert.Equal(TelegramBotTexts.Help, Assert.Single(_telegram.Sent).Text);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
        Assert.Empty(_relay.Queued);
    }

    [Fact]
    public async Task Echo_on_and_off_are_bot_commands_stored_for_the_user()
    {
        await LinkAnaAsync();

        await Send(AnaChat, 8, "/echo off");
        await Send(AnaChat, 9, "/ECHO On");

        Assert.Equal([TelegramBotTexts.EchoOff, TelegramBotTexts.EchoOn], _telegram.Sent.Select(s => s.Text));
        Assert.True(Assert.Single(await _db.AllAsync<WorkspaceSelection>()).EchoPrompts);
        Assert.Empty(_relay.Queued);
        Assert.Contains(TelegramCommandMenuService.Commands, c => c.Command == "echo");
    }

    [Fact]
    public async Task A_non_text_message_from_a_linked_chat_is_not_relayed()
    {
        await LinkAnaAsync();

        await Send(AnaChat, 8, null);

        Assert.Equal(TelegramBotTexts.OnlyText, Assert.Single(_telegram.Sent).Text);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
    }

    [Fact]
    public async Task Start_with_a_valid_code_from_a_group_links_nothing_and_points_to_a_private_chat()
    {
        const long Group = -500;
        var code = await new CreateLinkCodeHandler(_db.New(), new FixedSecrets(), _clock).ExecuteAsync(Ct, new CreateLinkCodeRequest(Ana));

        await SendFromGroup(Group, 1, $"/start {code.Code}");

        Assert.Empty(await _db.AllAsync<TelegramLink>());
        var reply = Assert.Single(_telegram.Sent);
        Assert.Equal(Group, reply.ChatId);
        Assert.Equal(TelegramBotTexts.PrivateChatOnly, reply.Text);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
    }

    [Theory]
    [InlineData("hello agent")]
    [InlineData("/new")]
    [InlineData("/status")]
    [InlineData(null)]
    public async Task A_group_message_never_reaches_an_agent_even_when_the_chat_id_is_linked(string? text)
    {
        await LinkAnaAsync();
        _relay.Online = true;

        // Same chat id as a linked chat, but the update says it is not private: nothing is trusted.
        await SendFromGroup(AnaChat, 8, text);

        Assert.Equal(TelegramBotTexts.PrivateChatOnly, Assert.Single(_telegram.Sent).Text);
        Assert.Empty(await _db.AllAsync<ConversationMessage>());
        Assert.Empty(await _db.AllAsync<Conversation>());
        Assert.Empty(_relay.Queued);
        Assert.Empty(_relay.Resets);
    }

    public sealed class FakeTelegramApi : ITelegramApi
    {
        public List<(long ChatId, string Text)> Sent { get; } = [];
        public List<(long ChatId, int MessageId, string Emoji)> Reactions { get; } = [];
        public Exception? ReactionFailure { get; set; }

        /// <summary>
        /// Outcomes of the next plain or topic sends, in order (one each): an exception fails that send, null lets it through.
        /// Once empty, sends succeed.
        /// </summary>
        public Queue<Exception?> SendFailures { get; } = new();

        /// <summary>When set, each plain send waits for it (after counting the attempt), honoring the caller's cancellation.</summary>
        public TaskCompletionSource? SendGate { get; set; }

        /// <summary>Every plain or topic send, failed ones included.</summary>
        public int SendAttempts { get; private set; }

        private Exception? NextSendFailure()
        {
            lock (Sent)
            {
                SendAttempts++;
                return SendFailures.TryDequeue(out var failure) ? failure : null;
            }
        }

        public async Task SendMessageAsync(long chatId, string text, CancellationToken ct)
        {
            if (NextSendFailure() is { } failure)
            {
                throw failure;
            }

            if (SendGate is { } gate)
            {
                await gate.Task.WaitAsync(ct);
            }

            lock (Sent)
            {
                Sent.Add((chatId, text));
            }
        }

        public Task SetReactionAsync(long chatId, int messageId, string emoji, CancellationToken ct)
        {
            if (ReactionFailure is { } failure)
            {
                return Task.FromException(failure);
            }

            Reactions.Add((chatId, messageId, emoji));
            return Task.CompletedTask;
        }

        private int _nextMessageId = 1000;

        /// <summary>Messages sent with buttons (also listed in <see cref="Sent"/>), by the message id they got.</summary>
        public List<(long ChatId, int MessageId, string Text, TelegramKeyboard Keyboard)> WithKeyboard { get; } = [];
        public List<(long ChatId, int MessageId, string Text, TelegramKeyboard Keyboard)> Edits { get; } = [];
        public List<(long ChatId, int MessageId)> Pins { get; } = [];
        public List<(string Id, string? Text)> Answers { get; } = [];
        public TelegramEditResult EditResult { get; set; } = TelegramEditResult.Edited;

        public Task<int> SendMessageAsync(long chatId, string text, TelegramKeyboard keyboard, CancellationToken ct)
        {
            lock (Sent)
            {
                var id = ++_nextMessageId;
                Sent.Add((chatId, text));
                WithKeyboard.Add((chatId, id, text, keyboard));
                return Task.FromResult(id);
            }
        }

        public Task<TelegramEditResult> EditMessageAsync(long chatId, int messageId, string text, TelegramKeyboard keyboard, CancellationToken ct)
        {
            lock (Sent)
            {
                Edits.Add((chatId, messageId, text, keyboard));
            }

            return Task.FromResult(EditResult);
        }

        public Task PinMessageAsync(long chatId, int messageId, CancellationToken ct)
        {
            Pins.Add((chatId, messageId));
            return Task.CompletedTask;
        }

        public Task AnswerCallbackAsync(string callbackQueryId, string? text, CancellationToken ct)
        {
            Answers.Add((callbackQueryId, text));
            return Task.CompletedTask;
        }

        public List<IReadOnlyList<TelegramCommand>> CommandMenus { get; } = [];
        public Exception? CommandMenuFailure { get; set; }

        public Task SetMyCommandsAsync(IReadOnlyList<TelegramCommand> commands, CancellationToken ct)
        {
            if (CommandMenuFailure is { } failure)
            {
                return Task.FromException(failure);
            }

            CommandMenus.Add(commands);
            return Task.CompletedTask;
        }

        /// <summary>Topic mode of the bot (BotFather); off by default, so the classic one-chat tests are unchanged.</summary>
        public bool TopicsEnabled { get; set; }

        /// <summary>Every message sent through the topic-aware send, with its topic (also listed in <see cref="Sent"/>).</summary>
        public List<(long ChatId, int? ThreadId, string Text, TelegramKeyboard? Keyboard)> InTopics { get; } = [];
        public List<(long ChatId, int ThreadId, string Name)> CreatedTopics { get; } = [];

        /// <summary>Topics the user deleted: sending into one fails with <see cref="TelegramTopicGoneException"/>.</summary>
        public HashSet<int> GoneTopics { get; } = [];

        private int _nextThreadId = 500;

        public Task<int> SendMessageAsync(long chatId, int? threadId, string text, TelegramKeyboard? keyboard, CancellationToken ct)
        {
            if (NextSendFailure() is { } sendFailure)
            {
                return Task.FromException<int>(sendFailure);
            }

            lock (Sent)
            {
                if (threadId is { } thread && GoneTopics.Contains(thread))
                {
                    throw new TelegramTopicGoneException("gone");
                }

                if (threadId is not null && TopicSendFailure is { } failure)
                {
                    throw failure;
                }

                var id = ++_nextMessageId;
                Sent.Add((chatId, text));
                InTopics.Add((chatId, threadId, text, keyboard));
                if (keyboard is not null)
                {
                    WithKeyboard.Add((chatId, id, text, keyboard));
                }

                return Task.FromResult(id);
            }
        }

        /// <summary>Every message sent with a quoted part, with its topic (its text is also listed in <see cref="Sent"/> and <see cref="InTopics"/>).</summary>
        public List<(long ChatId, int? ThreadId, TelegramQuotedText Message)> Quoted { get; } = [];

        public Task<int> SendQuotedMessageAsync(long chatId, int? threadId, TelegramQuotedText message, CancellationToken ct)
        {
            if (NextSendFailure() is { } sendFailure)
            {
                return Task.FromException<int>(sendFailure);
            }

            lock (Sent)
            {
                if (threadId is { } thread && GoneTopics.Contains(thread))
                {
                    throw new TelegramTopicGoneException("gone");
                }

                var id = ++_nextMessageId;
                Sent.Add((chatId, message.Text));
                InTopics.Add((chatId, threadId, message.Text, null));
                Quoted.Add((chatId, threadId, message));
                return Task.FromResult(id);
            }
        }

        /// <summary>When set, creating a topic fails with it (the bot lost the right, Telegram is down...).</summary>
        public Exception? CreateTopicFailure { get; set; }

        /// <summary>Every createForumTopic call, failed ones included.</summary>
        public int CreateTopicAttempts => Volatile.Read(ref _createTopicAttempts);

        private int _createTopicAttempts;

        /// <summary>When set, sending into a topic fails with it.</summary>
        public Exception? TopicSendFailure { get; set; }

        public Task<int> CreateTopicAsync(long chatId, string name, CancellationToken ct)
        {
            Interlocked.Increment(ref _createTopicAttempts);
            if (CreateTopicFailure is { } failure)
            {
                return Task.FromException<int>(failure);
            }

            lock (Sent)
            {
                var thread = ++_nextThreadId;
                CreatedTopics.Add((chatId, thread, name));
                return Task.FromResult(thread);
            }
        }

        /// <summary>Failures thrown, in order, by the next topic-mode reads before they succeed again.</summary>
        public Queue<Exception> TopicsEnabledFailures { get; } = new();

        /// <summary>When set, each topic-mode read waits for it, honoring the caller's cancellation.</summary>
        public TaskCompletionSource? TopicsEnabledGate { get; set; }

        public async Task<bool> TopicsEnabledAsync(CancellationToken ct)
        {
            if (TopicsEnabledGate is { } gate)
            {
                await gate.Task.WaitAsync(ct);
            }

            lock (Sent)
            {
                return TopicsEnabledFailures.TryDequeue(out var failure) ? throw failure : TopicsEnabled;
            }
        }

        /// <summary>Every deleteForumTopic call, in order, failed ones included.</summary>
        public List<(long ChatId, int ThreadId)> DeleteTopicCalls { get; } = [];

        /// <summary>Failures to throw, in order, before deletes succeed (flood control, outages...).</summary>
        public Queue<Exception> DeleteTopicFailures { get; } = new();

        public Task<bool> DeleteTopicAsync(long chatId, int threadId, CancellationToken ct)
        {
            lock (Sent)
            {
                DeleteTopicCalls.Add((chatId, threadId));
                if (DeleteTopicFailures.TryDequeue(out var failure))
                {
                    return Task.FromException<bool>(failure);
                }

                // A topic the user already deleted, or one this fake deleted before, is reported as gone.
                return Task.FromResult(GoneTopics.Add(threadId));
            }
        }

        /// <summary>Every reopenForumTopic call, in order; a topic in <see cref="GoneTopics"/> is reported gone.</summary>
        public List<(long ChatId, int ThreadId)> Reopens { get; } = [];
        public Exception? ReopenFailure { get; set; }

        public Task<bool> ReopenTopicAsync(long chatId, int threadId, CancellationToken ct)
        {
            lock (Sent)
            {
                Reopens.Add((chatId, threadId));
                return ReopenFailure is { } failure ? Task.FromException<bool>(failure) : Task.FromResult(!GoneTopics.Contains(threadId));
            }
        }

        /// <summary>Every draft sent, in order, failed ones excluded; empty text is the "Thinking…" placeholder.</summary>
        public List<(long ChatId, int? ThreadId, int DraftId, string Text, bool CanStop)> Drafts { get; } = [];
        public Exception? DraftFailure { get; set; }

        /// <summary>Failures thrown, in order, by the next draft calls (one each) before <see cref="DraftFailure"/> applies.</summary>
        public Queue<Exception> DraftFailures { get; } = new();
        public int DraftAttempts { get; private set; }

        /// <summary>Failures thrown, in order, by the next typing calls (one each).</summary>
        public Queue<Exception> TypingFailures { get; } = new();

        /// <summary>Every "typing" chat action sent, in order.</summary>
        public List<(long ChatId, int? ThreadId)> Typing { get; } = [];

        /// <summary>Completed after each draft or typing call, so tests can wait for the indicator's next refresh.</summary>
        public SemaphoreSlim IndicatorCalls { get; } = new(0);

        /// <summary>When set, each draft call waits for it (after counting the attempt), so tests can hold a send in progress.</summary>
        public TaskCompletionSource? DraftGate { get; set; }

        public async Task SendThinkingDraftAsync(long chatId, int? threadId, int draftId, string text, bool canStop, CancellationToken ct)
        {
            try
            {
                TaskCompletionSource? gate;
                lock (Sent)
                {
                    DraftAttempts++;
                    gate = DraftGate;
                }

                if (gate is not null)
                {
                    await gate.Task.WaitAsync(ct);
                }

                lock (Sent)
                {
                    if (DraftFailures.TryDequeue(out var once))
                    {
                        throw once;
                    }

                    if (DraftFailure is { } failure)
                    {
                        throw failure;
                    }

                    Drafts.Add((chatId, threadId, draftId, text, canStop));
                }
            }
            finally
            {
                IndicatorCalls.Release();
            }
        }

        /// <summary>Files users sent, by file id, as <see cref="DownloadFileAsync"/> serves them.</summary>
        public Dictionary<string, byte[]> Files { get; } = [];

        /// <summary>Every download asked for, in order.</summary>
        public List<string> Downloads { get; } = [];

        /// <summary>When set, every download fails with it.</summary>
        public Exception? DownloadFailure { get; set; }

        /// <summary>Released each time a download starts.</summary>
        public SemaphoreSlim DownloadStarted { get; } = new(0);

        /// <summary>When set, every download waits for it (or its token) before writing.</summary>
        public TaskCompletionSource? DownloadGate { get; set; }

        public async Task DownloadFileAsync(string fileId, Stream destination, CancellationToken ct)
        {
            byte[]? bytes;
            lock (Sent)
            {
                Downloads.Add(fileId);
                if (DownloadFailure is { } failure)
                {
                    throw failure;
                }

                bytes = Files.GetValueOrDefault(fileId);
            }

            DownloadStarted.Release();
            if (DownloadGate is { } gate)
            {
                await gate.Task.WaitAsync(ct);
            }

            await destination.WriteAsync(bytes ?? throw new InvalidOperationException("Unknown file."), ct);
        }

        public Task SendTypingAsync(long chatId, int? threadId, CancellationToken ct)
        {
            try
            {
                lock (Sent)
                {
                    if (TypingFailures.TryDequeue(out var failure))
                    {
                        return Task.FromException(failure);
                    }

                    Typing.Add((chatId, threadId));
                }

                return Task.CompletedTask;
            }
            finally
            {
                IndicatorCalls.Release();
            }
        }
    }

    /// <summary>The bot's name for topic links.</summary>
    public sealed class FakeBotInfo : ITelegramBotInfo
    {
        public bool Enabled => true;

        public Task<string?> GetUsernameAsync(CancellationToken ct) => Task.FromResult<string?>("maiordomus_test_bot");
    }

    public sealed class FakeAgentRelay : IAgentRelay
    {
        public bool Online { get; set; }
        public AgentPresence Presence { get; set; } = new(false, null, null);
        public List<Guid> Queued { get; } = [];
        public List<(Guid UserId, Guid ConversationId)> Resets { get; } = [];
        public List<Guid> DisconnectedTokens { get; } = [];

        /// <summary>Each user's machines, as the real hub would report them.</summary>
        public Dictionary<Guid, List<MachinePresence>> Machines { get; } = [];
        public List<(Guid UserId, string Machine, BridgeCommand Command)> Commands { get; } = [];
        public BridgeCommandOutcome? CommandOutcome { get; set; }

        public AgentPresence GetPresence(Guid userId) => Presence;

        public IReadOnlyList<MachinePresence> GetMachines(Guid userId) =>
            Machines.TryGetValue(userId, out var machines) ? [.. machines.OrderBy(m => m.Name, StringComparer.Ordinal)] : [];

        public Task<BridgeCommandOutcome> SendBridgeCommandAsync(Guid userId, string machine, BridgeCommand command, CancellationToken ct)
        {
            Commands.Add((userId, machine, command));
            var known = GetMachines(userId).FirstOrDefault(m => m.Name == machine);
            return Task.FromResult(CommandOutcome ?? (!BridgeRules.IsValid(command) ? BridgeCommandOutcome.Invalid
                : known is not { Online: true } ? BridgeCommandOutcome.MachineOffline
                : !known.BridgeAvailable ? BridgeCommandOutcome.NoBridge
                : BridgeCommandOutcome.Sent));
        }

        /// <summary>Commands sent with <see cref="RequestAsync"/>, in order.</summary>
        public List<(Guid UserId, string Machine, BridgeCommand Command, TimeSpan Timeout)> Requests { get; } = [];

        /// <summary>Answers for <see cref="RequestAsync"/> by command kind; ok with no fields when missing.</summary>
        public Dictionary<BridgeCommandKind, BridgeCommandResult> Results { get; } = [];

        public Task<BridgeCommandResult> RequestAsync(Guid userId, string machine, BridgeCommand command, TimeSpan timeout, CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add((userId, machine, command, timeout));
            }

            if (command.Kind == BridgeCommandKind.SendText)
            {
                // Typed text (through the delivery outbox) also shows where tests look for terminal commands, without its delivery id.
                lock (Commands)
                {
                    Commands.Add((userId, machine, command with { DeliveryId = null }));
                }
            }

            return Hold is { } hold ? AnswerAfterAsync(hold(command), userId, machine, command) : Task.FromResult(Answer(userId, machine, command));
        }

        /// <summary>When set, each <see cref="RequestAsync"/> is answered (from <see cref="Results"/> as they are then) once its task completes.</summary>
        public Func<BridgeCommand, Task>? Hold { get; set; }

        private async Task<BridgeCommandResult> AnswerAfterAsync(Task held, Guid userId, string machine, BridgeCommand command)
        {
            await held;
            return Answer(userId, machine, command);
        }

        private BridgeCommandResult Answer(Guid userId, string machine, BridgeCommand command)
        {
            var known = GetMachines(userId).FirstOrDefault(m => m.Name == machine);
            return !BridgeRules.IsValid(command) ? BridgeCommandResult.NotSent(BridgeCommandOutcome.Invalid)
                : known is not { Online: true } ? BridgeCommandResult.NotSent(BridgeCommandOutcome.MachineOffline)
                : command.NeedsTerminal && !known.BridgeAvailable ? BridgeCommandResult.NotSent(BridgeCommandOutcome.NoBridge)
                : Results.TryGetValue(command.Kind, out var result) ? result
                : new BridgeCommandResult(BridgeCommandOutcome.Sent, true);
        }

        /// <summary>Called on every <see cref="PromptQueuedAsync"/>, so tests can see what had happened by then.</summary>
        public Action? OnQueued { get; set; }

        public Task<bool> PromptQueuedAsync(Guid userId, CancellationToken ct)
        {
            OnQueued?.Invoke();
            Queued.Add(userId);
            return Task.FromResult(Online);
        }

        public Task ResetAsync(Guid userId, Guid conversationId, CancellationToken ct)
        {
            Resets.Add((userId, conversationId));
            return Task.CompletedTask;
        }

        public Task DisconnectTokenAsync(Guid tokenId, CancellationToken ct)
        {
            DisconnectedTokens.Add(tokenId);
            return Task.CompletedTask;
        }

        /// <summary>Prompts the chat asked to stop, in order; <see cref="CancelResult"/> is the answer.</summary>
        public List<(Guid UserId, Guid PromptId)> Cancels { get; } = [];
        public bool CancelResult { get; set; } = true;

        /// <summary>Called on every <see cref="CancelPromptAsync"/>, so tests can see what had happened by then.</summary>
        public Action? OnCancel { get; set; }

        public Task<bool> CancelPromptAsync(Guid userId, Guid promptId, CancellationToken ct)
        {
            OnCancel?.Invoke();
            lock (Cancels)
            {
                Cancels.Add((userId, promptId));
            }

            return Task.FromResult(CancelResult);
        }

        /// <summary>Work switches applied, in order.</summary>
        public List<(Guid UserId, bool Enabled)> WorkSwitches { get; } = [];

        public List<Guid> Slept { get; } = [];

        public Task SetWorkEnabledAsync(Guid userId, bool enabled, CancellationToken ct)
        {
            WorkSwitches.Add((userId, enabled));
            return Task.CompletedTask;
        }

        /// <summary>What <see cref="SleepAsync"/> reports as cancelled prompts.</summary>
        public int CancelledOnSleep { get; set; }

        public List<Guid> Woken { get; } = [];

        public Task<int> SleepAsync(Guid userId, CancellationToken ct)
        {
            Slept.Add(userId);
            return Task.FromResult(CancelledOnSleep);
        }

        public Task WakeAsync(Guid userId, CancellationToken ct)
        {
            Woken.Add(userId);
            return Task.CompletedTask;
        }
    }
}
