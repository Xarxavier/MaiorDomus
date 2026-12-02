using Maiordomus.Agent.Infrastructure.Guard;
using Maiordomus.Agent.Infrastructure.Hooks;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Maiordomus.Agent.Infrastructure.Remote;

/// <summary>The server's MCP tools, as seen from this machine.</summary>
internal interface IRemoteTools : IAsyncDisposable
{
    Task<IReadOnlyList<Tool>> ListToolsAsync(CancellationToken ct);

    Task<CallToolResult> CallAsync(CallToolRequestParams call, CancellationToken ct);
}

/// <summary>
/// The local stand-in for the server's MCP endpoint (<c>maiordomus-agent mcp-remote</c>, registered under the server key
/// <c>maiordomus</c>, so Claude still sees <c>mcp__maiordomus__*</c>). It lists the server's tools unchanged and forwards
/// each call, but first reads the run's taint marker: once email content has entered the run (the hooks server writes the
/// marker before releasing it), or when the marker cannot be read, only the read-only tools are forwarded and everything
/// else gets a tool error. The process that releases mail and the one gating writes share that marker, so this holds even
/// if Claude's PreToolUse hook did not run. It is also where a future "ask the user first" verdict would wait for the
/// answer before forwarding.
/// </summary>
internal sealed class RemoteToolProxy(IRemoteTools remote, RunTaint? run) : IToolProvider
{
    public async ValueTask<IReadOnlyList<Tool>> ListToolsAsync(CancellationToken ct) => await remote.ListToolsAsync(ct);

    public async Task<CallToolResult> CallAsync(CallToolRequestParams call, CancellationToken ct)
    {
        // No run state (started outside an agent run) counts as unreadable: reads only.
        var state = run?.Read() ?? TaintState.Unknown;
        var decision = ToolGuard.DecideTool(ToolGuard.RemoteToolName(call.Name), state);
        switch (decision.Verdict)
        {
            case GuardVerdict.Allow:
                return await ForwardAsync(call, ct);
            default:
                return Error(decision.Reason ?? ToolGuard.TaintedReason);
        }
    }

    private async Task<CallToolResult> ForwardAsync(CallToolRequestParams call, CancellationToken ct)
    {
        try
        {
            return await remote.CallAsync(call, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (McpException ex)
        {
            return Error($"The Maiordomus server refused the call: {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException or IOException)
        {
            return Error("The Maiordomus server could not be reached.");
        }
    }

    private static CallToolResult Error(string message) => new() { Content = [new TextContentBlock { Text = message }], IsError = true };
}

/// <summary>
/// The server's streamable HTTP MCP endpoint, with the agent's token, through the official C# SDK client. The connection
/// is opened on first use and kept; a transport failure (a server redeploy drops its MCP sessions) discards it so the next
/// request reconnects. Listing tools is retried once on a fresh connection; a tool call is not (it may have run already).
/// Redirects are never followed: the token goes only to the configured endpoint.
/// </summary>
internal sealed class McpRemoteTools(Uri endpoint, string token) : IRemoteTools
{
    /// <summary>
    /// Per HTTP request. Generous on purpose: terminal tools wait for the user's confirmation in chat and a clone can take
    /// minutes (the server bounds those itself).
    /// </summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Listing tools is quick; Claude waits for it at startup, so it must not hang for <see cref="RequestTimeout"/>.</summary>
    public static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = RequestTimeout };
    private readonly SemaphoreSlim _connect = new(1, 1);
    private McpClient? _client;

    public async Task<IReadOnlyList<Tool>> ListToolsAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ListTimeout);
        for (var attempt = 1; ; attempt++)
        {
            var client = await ClientAsync(timeout.Token);
            try
            {
                return [.. (await client.ListToolsAsync(cancellationToken: timeout.Token)).Select(t => t.ProtocolTool)];
            }
            catch (Exception ex) when (IsTransportFailure(ex, timeout.Token))
            {
                await DiscardAsync(client);
                if (attempt >= 2)
                {
                    throw;
                }
            }
        }
    }

    public async Task<CallToolResult> CallAsync(CallToolRequestParams call, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        try
        {
            return await client.CallToolAsync(call, ct);
        }
        catch (Exception ex) when (IsTransportFailure(ex, ct))
        {
            await DiscardAsync(client);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        _http.Dispose();
        _connect.Dispose();
    }

    /// <summary>Anything but an answer from the server (a protocol error is one) or the caller cancelling.</summary>
    private static bool IsTransportFailure(Exception ex, CancellationToken ct) =>
        ex is not McpProtocolException && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    private async Task DiscardAsync(McpClient client)
    {
        await _connect.WaitAsync();
        try
        {
            if (ReferenceEquals(_client, client))
            {
                _client = null;
            }
        }
        finally
        {
            _connect.Release();
        }

        try
        {
            await client.DisposeAsync();
        }
        catch (Exception)
        {
            // Best effort: the connection is broken already.
        }
    }

    private async Task<McpClient> ClientAsync(CancellationToken ct)
    {
        if (_client is { } existing)
        {
            return existing;
        }

        await _connect.WaitAsync(ct);
        try
        {
            if (_client is null)
            {
                var transport = new HttpClientTransport(
                    new HttpClientTransportOptions
                    {
                        Endpoint = endpoint,
                        Name = Shared.ReadOnlyMcpTools.ServerKey,
                        AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" },
                        ConnectionTimeout = TimeSpan.FromSeconds(30),
                    },
                    _http,
                    loggerFactory: null,
                    ownsHttpClient: false);
                _client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            }

            return _client;
        }
        finally
        {
            _connect.Release();
        }
    }
}
