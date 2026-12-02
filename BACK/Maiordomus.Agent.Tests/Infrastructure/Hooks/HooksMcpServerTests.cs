using System.IO.Pipelines;
using Maiordomus.Agent.Infrastructure.Guard;
using Maiordomus.Agent.Infrastructure.Hooks;
using Maiordomus.Agent.Infrastructure.Mail;
using Maiordomus.Agent.Infrastructure.Vault;
using Maiordomus.Agent.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

/// <summary>The real MCP server over in-memory streams, driven by the SDK's own client, like Claude drives it.</summary>
public sealed class HooksMcpServerTests : IAsyncDisposable
{
    private static readonly HookDefinition Deploy = new(
        "deploy", "Deploy the site.", "deploy-tool", [], new Dictionary<string, string>(), TimeSpan.FromSeconds(5));

    private readonly FakeMailConnector _mail = new();
    private readonly CountingExecutor _executor = new();
    private const string Session = "session-1";

    private readonly RunTaint _run = RunTaint.Create(tainted: false);
    private readonly TaintedSessions _sessions = new(Path.Combine(Path.GetTempPath(), "maiordomus-mcp-tests-" + Guid.NewGuid().ToString("N"), TaintedSessions.FileName));
    private readonly CancellationTokenSource _stop = new();
    private Task? _server;
    private McpClient? _client;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        await _stop.CancelAsync();
        if (_server is not null)
        {
            try
            {
                await _server;
            }
            catch (OperationCanceledException)
            {
            }
        }

        _stop.Dispose();
        _run.Delete();
        var store = Path.GetDirectoryName(_sessions.Path)!;
        if (Directory.Exists(store))
        {
            Directory.Delete(store, recursive: true);
        }
    }

    /// <summary>A recorder for <paramref name="run"/>; the guard's heartbeat is there unless <paramref name="guardRan"/> is false.</summary>
    private TaintRecorder Recorder(RunTaint run, bool guardRan = true)
    {
        if (guardRan)
        {
            run.WriteHeartbeat();
        }

        return new TaintRecorder(run, _sessions, Session);
    }

    private async Task<McpClient> StartAsync(TaintRecorder? taint)
    {
        var vault = new VaultDocument { MailAccounts = [VaultTestData.Work()] };
        var mail = new MailToolCatalog(_ => Task.FromResult(vault), _mail);
        var router = new LocalToolRouter(new HooksToolCatalog([Deploy], _executor), mail, taint);

        var toServer = new Pipe();
        var toClient = new Pipe();
        var transport = new StreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream(), "test");
        _server = HooksMcpServer.RunAsync(router, transport, _stop.Token);
        _client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()), cancellationToken: Ct);
        return _client;
    }

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    [Fact]
    public async Task Lists_the_mail_tools_and_the_user_hooks_together()
    {
        var client = await StartAsync(Recorder(_run));

        var tools = await client.ListToolsAsync(cancellationToken: Ct);

        Assert.Equal(["mail_accounts", "mail_folders", "mail_search", "mail_read", "deploy"], tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Mail_tools_go_to_the_mail_catalog_and_other_names_to_the_hooks()
    {
        var client = await StartAsync(Recorder(_run));

        var accounts = await client.CallToolAsync("mail_accounts", new Dictionary<string, object?>(), cancellationToken: Ct);
        var deploy = await client.CallToolAsync("deploy", new Dictionary<string, object?>(), cancellationToken: Ct);

        Assert.Contains("work: ana@example.com", Text(accounts));
        Assert.Equal(1, _executor.Calls);
        Assert.NotEqual(true, deploy.IsError);
        // Listing accounts returns only what the user typed: the run stays clean.
        Assert.Equal(TaintState.Clean, _run.Read());
        Assert.False(_sessions.IsTainted(Session));
    }

    [Theory]
    [InlineData("mail_search")]
    [InlineData("mail_folders")]
    public async Task After_mail_content_user_hooks_refuse_to_run_for_the_rest_of_the_process(string mailTool)
    {
        var client = await StartAsync(Recorder(_run));

        await client.CallToolAsync(mailTool, new Dictionary<string, object?> { ["account"] = "work" }, cancellationToken: Ct);
        var deploy = await client.CallToolAsync("deploy", new Dictionary<string, object?>(), cancellationToken: Ct);

        Assert.True(deploy.IsError);
        Assert.Equal(LocalToolRouter.HooksDisabledMessage, Text(deploy));
        Assert.Equal(0, _executor.Calls);
    }

    [Fact]
    public async Task The_taint_marker_is_on_disk_before_the_mail_tool_even_connects()
    {
        TaintState? whenConnecting = null;
        _mail.OnConnect = () => whenConnecting = new RunTaint(_run.Directory).Read();
        _mail.Message = new MailMessageView(42, null, "x", "y", "", "s", false, "body", false, null, []);
        bool? sessionRecordedWhenConnecting = null;
        _mail.OnConnect += () => sessionRecordedWhenConnecting = _sessions.IsTainted(Session);
        var client = await StartAsync(Recorder(_run));

        var read = await client.CallToolAsync("mail_read", new Dictionary<string, object?> { ["account"] = "work", ["folder"] = "INBOX", ["uid"] = 42 }, cancellationToken: Ct);

        Assert.NotEqual(true, read.IsError);
        Assert.Equal(TaintState.Tainted, whenConnecting);
        Assert.True(sessionRecordedWhenConnecting);
        Assert.Equal(TaintState.Tainted, _run.Read());
    }

    [Fact]
    public async Task A_run_that_starts_tainted_blocks_hooks_from_the_first_call()
    {
        _run.MarkTainted("resumed a conversation that read email");
        var client = await StartAsync(Recorder(_run));

        var deploy = await client.CallToolAsync("deploy", new Dictionary<string, object?>(), cancellationToken: Ct);

        Assert.True(deploy.IsError);
        Assert.Equal(0, _executor.Calls);
    }

    [Fact]
    public async Task When_the_taint_cannot_be_recorded_no_mail_content_is_returned()
    {
        // The guard ran, but the session store is unreadable: the session cannot be recorded, so nothing is released.
        Directory.CreateDirectory(Path.GetDirectoryName(_sessions.Path)!);
        File.WriteAllText(_sessions.Path, "null");
        _mail.Messages = [new MailSummary(1, null, "x", "secret subject", "", false)];
        var client = await StartAsync(Recorder(_run));

        var search = await client.CallToolAsync("mail_search", new Dictionary<string, object?> { ["account"] = "work" }, cancellationToken: Ct);
        var deploy = await client.CallToolAsync("deploy", new Dictionary<string, object?>(), cancellationToken: Ct);

        Assert.True(search.IsError);
        Assert.Equal(LocalToolRouter.TaintUnrecordedMessage, Text(search));
        Assert.Empty(_mail.Connected);
        Assert.True(deploy.IsError);
        Assert.Equal(0, _executor.Calls);
    }

    [Theory]
    [InlineData("mail_accounts")]
    [InlineData("mail_search")]
    public async Task Outside_a_guarded_run_the_mail_tools_refuse_and_hooks_keep_working(string mailTool)
    {
        _mail.Messages = [new MailSummary(1, null, "x", "secret subject", "", false)];
        var client = await StartAsync(taint: null);

        var mail = await client.CallToolAsync(mailTool, new Dictionary<string, object?> { ["account"] = "work" }, cancellationToken: Ct);
        var deploy = await client.CallToolAsync("deploy", new Dictionary<string, object?>(), cancellationToken: Ct);

        Assert.True(mail.IsError);
        Assert.Equal(LocalToolRouter.MailOutsideRunMessage, Text(mail));
        Assert.Empty(_mail.Connected);
        Assert.NotEqual(true, deploy.IsError);
        Assert.Equal(1, _executor.Calls);
    }

    [Theory]
    [InlineData("mail_search")]
    [InlineData("mail_read")]
    [InlineData("mail_folders")]
    public async Task Without_the_guards_heartbeat_no_mail_content_is_released(string mailTool)
    {
        _mail.Messages = [new MailSummary(1, null, "x", "secret subject", "", false)];
        var client = await StartAsync(Recorder(_run, guardRan: false));

        var result = await client.CallToolAsync(mailTool, new Dictionary<string, object?> { ["account"] = "work", ["folder"] = "INBOX", ["uid"] = 1 }, cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Equal(LocalToolRouter.GuardNotRunMessage, Text(result));
        Assert.Empty(_mail.Connected);
    }

    [Fact]
    public async Task Listing_accounts_needs_no_heartbeat_because_it_releases_nothing_from_the_mail_server()
    {
        var client = await StartAsync(Recorder(_run, guardRan: false));

        var accounts = await client.CallToolAsync("mail_accounts", new Dictionary<string, object?>(), cancellationToken: Ct);

        Assert.NotEqual(true, accounts.IsError);
    }

    private sealed class CountingExecutor : IHookExecutor
    {
        public int Calls { get; private set; }

        public Task<HookExecutionResult> ExecuteAsync(HookDefinition hook, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HookExecutionResult(0, "deployed", "", TimedOut: false));
        }
    }
}
