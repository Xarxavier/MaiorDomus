using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Conversations;
using Maiordomus.Application.Features.Conversations.ReceiveInboundMessage;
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

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var result = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        return JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count)).RootElement.Clone();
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
        Assert.Equal("session-1", check.Set<Conversation>().Single().ClaudeSessionId);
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
