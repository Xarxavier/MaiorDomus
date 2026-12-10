using System.IO.Pipelines;
using System.Net;
using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Guard;
using Maiordomus.Agent.Infrastructure.Hooks;
using Maiordomus.Agent.Infrastructure.Remote;
using Maiordomus.Shared;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Maiordomus.Agent.Tests.Infrastructure.Remote;

public sealed class RemoteToolProxyTests : IDisposable
{
    private readonly FakeRemote _remote = new();
    private readonly RunTaint _run = RunTaint.Create(tainted: false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _run.Delete();

    private RemoteToolProxy Proxy(RunTaint? run) => new(_remote, run);

    private static CallToolRequestParams Call(string name) =>
        new() { Name = name, Arguments = new Dictionary<string, JsonElement> { ["text"] = JsonSerializer.SerializeToElement("hello") } };

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    public static TheoryData<string> WriteTools => ["mem_save", "note_save", "reminder_create", "finance_transaction_add", "terminal_send", "terminal_update", "repo_clone", "message_react", "a_tool_added_next_year"];

    public static TheoryData<string> ReadTools => [.. ReadOnlyMcpTools.Names];

    [Theory]
    [MemberData(nameof(WriteTools))]
    [MemberData(nameof(ReadTools))]
    public async Task A_clean_run_forwards_every_call_unchanged(string tool)
    {
        var call = Call(tool);

        var result = await Proxy(_run).CallAsync(call, Ct);

        Assert.NotEqual(true, result.IsError);
        Assert.Same(call, Assert.Single(_remote.Calls));
    }

    [Theory]
    [MemberData(nameof(WriteTools))]
    public async Task A_tainted_run_refuses_every_write_without_reaching_the_server(string tool)
    {
        _run.MarkTainted("mail_read returned email content");

        var result = await Proxy(_run).CallAsync(Call(tool), Ct);

        Assert.True(result.IsError);
        Assert.Equal(ToolGuard.TaintedReason, Text(result));
        Assert.Empty(_remote.Calls);
    }

    [Theory]
    [MemberData(nameof(ReadTools))]
    public async Task A_tainted_run_still_forwards_the_read_only_tools(string tool)
    {
        _run.MarkTainted("mail_read returned email content");

        var result = await Proxy(_run).CallAsync(Call(tool), Ct);

        Assert.NotEqual(true, result.IsError);
        Assert.Single(_remote.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unreadable_marker_or_no_run_at_all_refuses_writes_and_forwards_reads(bool vanishedRun)
    {
        var run = vanishedRun ? new RunTaint(Path.Combine(Path.GetTempPath(), RunTaint.DirectoryPrefix + "gone-" + Guid.NewGuid().ToString("N"))) : null;

        var write = await Proxy(run).CallAsync(Call("mem_save"), Ct);
        var read = await Proxy(run).CallAsync(Call("mem_search"), Ct);

        Assert.True(write.IsError);
        Assert.NotEqual(true, read.IsError);
        Assert.Equal("mem_search", Assert.Single(_remote.Calls).Name);
    }

    [Fact]
    public async Task The_taint_is_read_on_every_call_so_mail_read_mid_run_closes_writes_at_once()
    {
        var proxy = Proxy(_run);

        var before = await proxy.CallAsync(Call("note_save"), Ct);
        _run.MarkTainted("mail_search returned email content");
        var after = await proxy.CallAsync(Call("note_save"), Ct);

        Assert.NotEqual(true, before.IsError);
        Assert.True(after.IsError);
        Assert.Single(_remote.Calls);
    }

    [Fact]
    public async Task Server_failures_become_tool_errors()
    {
        _remote.Failure = new HttpRequestException("down", null, HttpStatusCode.BadGateway);
        var unreachable = await Proxy(_run).CallAsync(Call("mem_search"), Ct);
        _remote.Failure = new McpException("bad request");
        var refused = await Proxy(_run).CallAsync(Call("mem_search"), Ct);

        Assert.Equal("The Maiordomus server could not be reached.", Text(unreachable));
        Assert.Contains("refused the call", Text(refused));
    }

    [Fact]
    public async Task Through_mcp_the_tool_list_is_forwarded_unchanged_and_writes_are_gated()
    {
        _run.MarkTainted("mail_read returned email content");
        var toServer = new Pipe();
        var toClient = new Pipe();
        using var stop = new CancellationTokenSource();
        var server = HooksMcpServer.RunAsync(Proxy(_run), new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "test"), stop.Token);
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: Ct))
        {
            var tools = await client.ListToolsAsync(cancellationToken: Ct);
            var save = await client.CallToolAsync("mem_save", new Dictionary<string, object?> { ["content"] = "x" }, cancellationToken: Ct);
            var search = await client.CallToolAsync("mem_search", new Dictionary<string, object?> { ["query"] = "x" }, cancellationToken: Ct);

            var mem = tools.Single(t => t.Name == "mem_search").ProtocolTool;
            Assert.True(mem.Annotations?.ReadOnlyHint);
            Assert.Equal("Search memories.", mem.Description);
            Assert.Equal("object", mem.InputSchema.GetProperty("type").GetString());
            Assert.True(save.IsError);
            Assert.NotEqual(true, search.IsError);
        }

        await stop.CancelAsync();
        try
        {
            await server;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class FakeRemote : IRemoteTools
    {
        public List<CallToolRequestParams> Calls { get; } = [];

        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<Tool>> ListToolsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Tool>>(
        [
            new Tool
            {
                Name = "mem_search",
                Description = "Search memories.",
                InputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { query = new { type = "string" } } }),
                Annotations = new ToolAnnotations { ReadOnlyHint = true },
            },
            new Tool { Name = "mem_save", Description = "Save a memory.", InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) },
        ]);

        public Task<CallToolResult> CallAsync(CallToolRequestParams call, CancellationToken ct)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Calls.Add(call);
            return Task.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = "ok:" + call.Name }] });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
