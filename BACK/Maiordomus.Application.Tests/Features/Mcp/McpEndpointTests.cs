using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Tests.Features.Mcp;

/// <summary>Drives /api/mcp over raw JSON-RPC, as a remote MCP client would.</summary>
public class McpEndpointTests
{
    private const string ProtocolVersion = "2025-06-18";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<HttpClient> McpClientAsync(TestHostFactory factory, string email)
    {
        var session = await factory.SignedInClientAsync(email);
        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "agent" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.GetProperty("token").GetString());
        return client;
    }

    private static HttpRequestMessage RpcRequest(string method, object? parameters, int id = 1)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        return request;
    }

    /// <summary>The JSON-RPC response, whether the server answered plain JSON or one SSE message.</summary>
    private static async Task<JsonElement> RpcAsync(HttpClient client, string method, object? parameters = null)
    {
        var response = await client.SendAsync(RpcRequest(method, parameters), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(Ct);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            body = body.Split('\n').Last(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..].Trim();
        }

        var message = JsonDocument.Parse(body).RootElement;
        Assert.False(message.TryGetProperty("error", out var error), error.ToString());
        return message.GetProperty("result");
    }

    private static Task<JsonElement> CallAsync(HttpClient client, string tool, object arguments) =>
        RpcAsync(client, "tools/call", new { name = tool, arguments });

    private static string Text(JsonElement callResult) =>
        callResult.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static Task<JsonElement> InitializeAsync(HttpClient client) =>
        RpcAsync(client, "initialize", new
        {
            protocolVersion = ProtocolVersion,
            capabilities = new { },
            clientInfo = new { name = "test-client", version = "1.0.0" }
        });

    [Fact]
    public async Task A_token_client_initializes_lists_the_memory_tools_saves_and_searches()
    {
        using var factory = new TestHostFactory();
        var client = await McpClientAsync(factory, "ana@example.com");

        var init = await InitializeAsync(client);
        Assert.Equal("maiordomus", init.GetProperty("serverInfo").GetProperty("name").GetString());

        var tools = (await RpcAsync(client, "tools/list")).GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Subset(new HashSet<string?>(tools), new HashSet<string?> { "mem_save", "mem_search", "mem_get", "mem_context", "mem_delete", "mem_pin" });

        var saved = await CallAsync(client, "mem_save", new
        {
            type = "preference",
            title = "Coffee",
            content = "What: no sugar. Why: <private>doctor said so</private>",
            topic_key = "food/coffee"
        });
        Assert.False(saved.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        var savedJson = JsonDocument.Parse(Text(saved)).RootElement;
        Assert.Equal("created", savedJson.GetProperty("action").GetString());
        var id = savedJson.GetProperty("id").GetGuid();

        var found = JsonDocument.Parse(Text(await CallAsync(client, "mem_search", new { query = "coffee" }))).RootElement;
        var hit = Assert.Single(found.EnumerateArray());
        Assert.Equal(id, hit.GetProperty("id").GetGuid());
        Assert.Equal("What: no sugar. Why: [REDACTED]", hit.GetProperty("preview").GetString());

        await using var db = factory.Db();
        var row = await db.Set<Observation>().SingleAsync(Ct);
        var ana = await db.Set<User>().SingleAsync(u => u.Email == "ana@example.com", Ct);
        Assert.Equal(ana.Id, row.UserId);
        Assert.Equal("food/coffee", row.TopicKey);
    }

    [Fact]
    public async Task Business_errors_come_back_as_tool_errors_with_the_msn_code()
    {
        using var factory = new TestHostFactory();
        var client = await McpClientAsync(factory, "ana@example.com");
        await InitializeAsync(client);

        var result = await CallAsync(client, "mem_save", new { type = "opinion", title = "t", content = "c" });

        Assert.True(result.GetProperty("isError").GetBoolean());
        Assert.Contains("msnMemoryInvalidType", Text(result));
    }

    [Fact]
    public async Task Terminal_tools_are_served_and_act_only_with_a_chat_to_confirm_on()
    {
        using var factory = new TestHostFactory();
        var client = await McpClientAsync(factory, "ana@example.com");
        await InitializeAsync(client);

        var tools = (await RpcAsync(client, "tools/list")).GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()).ToList();
        var tabs = JsonDocument.Parse(Text(await CallAsync(client, "terminal_tabs", new { }))).RootElement;
        var open = await CallAsync(client, "terminal_open_tab", new { path = "/srv/dev/x" });

        Assert.Subset(new HashSet<string?>(tools), new HashSet<string?> { "terminal_tabs", "repo_clone", "terminal_open_tab", "terminal_send", "terminal_update" });
        Assert.Empty(tabs.GetProperty("machines").EnumerateArray());
        // No agent is online in the test host: nothing can be targeted, let alone run without a confirmation.
        Assert.True(open.GetProperty("isError").GetBoolean());
        Assert.Contains("msnTerminalNoMachine", Text(open));
    }

    [Fact]
    public async Task Tools_only_see_the_token_owners_memories()
    {
        using var factory = new TestHostFactory();
        var ana = await McpClientAsync(factory, "ana@example.com");
        var bob = await McpClientAsync(factory, "bob@example.com");
        await InitializeAsync(ana);
        await InitializeAsync(bob);
        var anas = JsonDocument.Parse(Text(await CallAsync(ana, "mem_save", new { type = "fact", title = "Wifi", content = "Password in the drawer" }))).RootElement.GetProperty("id").GetGuid();

        Assert.Empty(JsonDocument.Parse(Text(await CallAsync(bob, "mem_search", new { query = "wifi" }))).RootElement.EnumerateArray());
        var get = await CallAsync(bob, "mem_get", new { id = anas });
        Assert.True(get.GetProperty("isError").GetBoolean());
        Assert.Contains("msnMemoryNotFound", Text(get));
        Assert.Empty(JsonDocument.Parse(Text(await CallAsync(bob, "mem_context", new { }))).RootElement.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task No_token_is_401()
    {
        using var factory = new TestHostFactory();

        var response = await factory.CreateHttpsClient().SendAsync(RpcRequest("tools/list", null), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task An_invalid_token_is_401()
    {
        using var factory = new TestHostFactory();
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "mdt_unknown");

        var response = await client.SendAsync(RpcRequest("tools/list", null), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_session_cookie_is_not_accepted()
    {
        using var factory = new TestHostFactory();
        var session = await factory.SignedInClientAsync("ana@example.com");

        var response = await session.SendAsync(RpcRequest("tools/list", null), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
