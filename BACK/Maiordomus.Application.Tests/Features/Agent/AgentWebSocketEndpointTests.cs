using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
using Maiordomus.Application.Features.Workspace.SetAsleep;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Agents;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Maiordomus.Application.Tests.Features.Agent;

public class AgentWebSocketEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> TokenAsync(TestHostFactory factory, string email)
    {
        var session = await factory.SignedInClientAsync(email);
        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "agent" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        return created.GetProperty("token").GetString()!;
    }

    private static Task<WebSocket> ConnectAsync(TestHostFactory factory, string token)
    {
        var client = factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {token}";
        return client.ConnectAsync(new Uri(factory.Server.BaseAddress, "api/agent/ws"), Ct);
    }

    /// <summary>The next frame, skipping the Work switch every connect carries unless <paramref name="workState"/>.</summary>
    private static async Task<JsonElement> ReceiveAsync(WebSocket socket, bool workState = false)
    {
        var buffer = new byte[64 * 1024];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            var frame = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count)).RootElement.Clone();
            if (workState || frame.GetProperty("type").GetString() is not ("work_enabled" or "work_disabled"))
            {
                return frame;
            }
        }
    }

    private static Task SendAsync(WebSocket socket, object frame) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame)), WebSocketMessageType.Text, true, Ct);

    [Fact]
    public async Task A_pending_prompt_round_trips_through_the_agent_socket()
    {
        var channel = new AgentHubTests.FakeChannel();
        using var factory = new TestHostFactory();
        factory.TestServices = services => services.AddSingleton<IChatChannel>(channel);
        var token = await TokenAsync(factory, "ana@example.com");
        Guid userId;
        await using (var db = factory.Db())
        {
            userId = db.Set<User>().Single(u => u.Email == "ana@example.com").Id;
        }

        ReceiveInboundMessageResponse queued;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            queued = await scope.ServiceProvider.GetRequiredService<IReceiveInboundMessageHandler>().ExecuteAsync(Ct,
                new ReceiveInboundMessageRequest(userId, ConversationChannels.Telegram, "100", "100:1", "hello agent"));
        }

        using var socket = await ConnectAsync(factory, token);
        await SendAsync(socket, new { type = "hello", agentVersion = "0.1.0", claudeVersion = "2.1" });
        var prompt = await ReceiveAsync(socket);
        await SendAsync(socket, new { type = "reply", id = prompt.GetProperty("id").GetString(), text = "hello human", sessionId = "session-1" });
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", Ct);

        Assert.Equal("prompt", prompt.GetProperty("type").GetString());
        Assert.Equal(queued.MessageId.ToString(), prompt.GetProperty("id").GetString());
        Assert.Equal("hello agent", prompt.GetProperty("text").GetString());
        await WaitUntilAsync(() => channel.Sent.Count == 1);
        Assert.Equal([("100", "hello human")], channel.Sent);
        await using var check = factory.Db();
        Assert.Equal(ConversationMessageStatus.Answered, check.Set<ConversationMessage>().Single(m => m.Id == queued.MessageId).Status);
        Assert.Equal("session-1", check.Set<ConversationSession>().Single().ClaudeSessionId);
        Assert.Single(check.Set<ConversationMessage>(), m => m.Direction == ConversationMessageDirection.Outbound && m.Text == "hello human");
    }

    [Fact]
    public async Task Revoking_the_token_closes_its_live_agent_socket()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");
        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "agent" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        using var socket = await ConnectAsync(factory, created.GetProperty("token").GetString()!);
        await SendAsync(socket, new { type = "hello", agentVersion = "0.1.0", claudeVersion = "2.1" });

        var revoked = await session.DeleteAsync($"/api/tokens/{created.GetProperty("id").GetString()}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal("work_enabled", (await ReceiveAsync(socket, workState: true)).GetProperty("type").GetString());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var result = await socket.ReceiveAsync(new byte[1024], timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
        Assert.Equal(AgentHub.RevokedReason, socket.CloseStatusDescription);
    }

    [Fact]
    public async Task Agents_of_two_machines_stay_connected_and_the_machine_header_names_them()
    {
        using var factory = new TestHostFactory();
        var token = await TokenAsync(factory, "ana@example.com");
        Guid userId;
        await using (var db = factory.Db())
        {
            userId = db.Set<User>().Single(u => u.Email == "ana@example.com").Id;
        }

        async Task<WebSocket> ConnectAsMachineAsync(string machine)
        {
            var client = factory.Server.CreateWebSocketClient();
            client.ConfigureRequest = request =>
            {
                request.Headers.Authorization = $"Bearer {token}";
                request.Headers[AgentHub.MachineHeader] = machine;
            };
            var socket = await client.ConnectAsync(new Uri(factory.Server.BaseAddress, "api/agent/ws"), Ct);
            await SendAsync(socket, new { type = "hello", agentVersion = "0.2.0", claudeVersion = "2", machine });
            return socket;
        }

        using var desk = await ConnectAsMachineAsync("desk");
        using var laptop = await ConnectAsMachineAsync("laptop");
        var relay = factory.Services.GetRequiredService<IAgentRelay>();
        await WaitUntilAsync(() => relay.GetMachines(userId).Count(m => m.Online) == 2);

        Assert.Equal(["desk", "laptop"], relay.GetMachines(userId).Where(m => m.Online).Select(m => m.Name));
        Assert.Equal(WebSocketState.Open, desk.State);
        Assert.Equal(WebSocketState.Open, laptop.State);
    }

    [Fact]
    public async Task A_bad_token_is_rejected_with_401()
    {
        using var factory = new TestHostFactory();
        var client = factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer mdt_not-a-real-token";

        var error = await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync(new Uri(factory.Server.BaseAddress, "api/agent/ws"), Ct));

        Assert.Contains("401", error.Message);
    }

    private static async Task<Guid> UserIdAsync(TestHostFactory factory, string email)
    {
        await using var db = factory.Db();
        return db.Set<User>().Single(u => u.Email == email).Id;
    }

    private static async Task SetAsleepAsync(TestHostFactory factory, Guid userId, bool asleep)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISetAsleepHandler>().ExecuteAsync(Ct, new SetAsleepRequest(userId, asleep));
    }

    private static HttpClient TokenClient(TestHostFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task While_asleep_the_upgrade_itself_is_refused_with_409_and_the_asleep_state_header()
    {
        using var factory = new TestHostFactory();
        var token = await TokenAsync(factory, "ana@example.com");
        var userId = await UserIdAsync(factory, "ana@example.com");
        await SetAsleepAsync(factory, userId, asleep: true);
        using var plain = TokenClient(factory, token);

        var upgrade = await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(factory, token));
        var response = await plain.GetAsync("/api/agent/ws", Ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Contains("409", upgrade.Message);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal([AgentHub.AsleepState], response.Headers.GetValues(AgentHub.StateHeader));
        Assert.Equal("msnAgentAsleep", body.GetProperty("message").GetString());
        Assert.False(factory.Services.GetRequiredService<IAgentRelay>().GetPresence(userId).Online);
    }

    [Fact]
    public async Task After_wake_the_agent_connects_and_is_told_the_work_switch_first()
    {
        using var factory = new TestHostFactory();
        var token = await TokenAsync(factory, "ana@example.com");
        var userId = await UserIdAsync(factory, "ana@example.com");
        await SetAsleepAsync(factory, userId, asleep: true);
        await SetAsleepAsync(factory, userId, asleep: false);
        await factory.Services.GetRequiredService<IAgentRelay>().WakeAsync(userId, Ct);

        using var socket = await ConnectAsync(factory, token);
        var first = await ReceiveAsync(socket, workState: true);

        Assert.Equal("work_enabled", first.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Agent_state_contract_is_exactly_awake_and_work_enabled_as_json_booleans()
    {
        using var factory = new TestHostFactory();
        using var ana = TokenClient(factory, await TokenAsync(factory, "ana@example.com"));

        var response = await ana.GetAsync("/api/agent/state", Ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(["awake", "workEnabled"], body.EnumerateObject().Select(p => p.Name));
        Assert.All(body.EnumerateObject(), p => Assert.Equal(JsonValueKind.True, p.Value.ValueKind));
    }

    [Fact]
    public async Task Agent_state_tells_the_token_owner_whether_to_wake_and_whether_work_is_on()
    {
        using var factory = new TestHostFactory();
        var token = await TokenAsync(factory, "ana@example.com");
        var bobToken = await TokenAsync(factory, "bob@example.com");
        using var ana = TokenClient(factory, token);
        using var bob = TokenClient(factory, bobToken);

        var awake = await ana.GetFromJsonAsync<JsonElement>("/api/agent/state", Ct);
        await SetAsleepAsync(factory, await UserIdAsync(factory, "ana@example.com"), asleep: true);
        var asleep = await ana.GetFromJsonAsync<JsonElement>("/api/agent/state", Ct);
        var bobState = await bob.GetFromJsonAsync<JsonElement>("/api/agent/state", Ct);

        Assert.Equal("{\"awake\":true,\"workEnabled\":true}", awake.GetRawText());
        Assert.Equal("{\"awake\":false,\"workEnabled\":false}", asleep.GetRawText());
        Assert.True(bobState.GetProperty("awake").GetBoolean());
    }

    [Fact]
    public async Task Agent_state_needs_a_personal_token()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var withCookie = await session.GetAsync("/api/agent/state", Ct);
        var anonymous = await factory.CreateClient().GetAsync("/api/agent/state", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, withCookie.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task A_session_cookie_cannot_open_the_agent_socket()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var response = await session.GetAsync("/api/agent/ws", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50, Ct);
        }
    }
}
