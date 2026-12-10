using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Infrastructure.Bridge;

/// <summary>
/// One connection to a terminal's bridge: newline-delimited JSON over loopback TCP, authenticated with
/// the token of the discovery file. Requests get exactly one response with the same id; events arrive
/// at any time and are handed to the owner. The token is sent once and never logged.
/// </summary>
internal sealed class BridgeClient : IAsyncDisposable
{
    public const int MaxLineBytes = 1024 * 1024;
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The optional behaviors the agent asks for in its own hello: <c>turn_prompt</c> (send the user's prompt with
    /// <c>turn_finished</c>). A terminal that does not know the field ignores it.
    /// </summary>
    public static readonly IReadOnlyList<string> ClientFeatures = ["turn_prompt"];

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly TcpClient _socket;
    private readonly NetworkStream _stream;

    // Reads go through a buffer (lines are read byte by byte); writes go straight to the socket under the lock.
    private readonly BufferedStream _input;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<BridgeClient, JsonObject, Task> _onEvent;
    private int _nextId;
    private Task _reader = Task.CompletedTask;

    private BridgeClient(BridgeEndpoint endpoint, TcpClient socket, Func<BridgeClient, JsonObject, Task> onEvent)
    {
        Endpoint = endpoint;
        _socket = socket;
        _stream = socket.GetStream();
        _input = new BufferedStream(_stream, 16 * 1024);
        _onEvent = onEvent;
    }

    public BridgeEndpoint Endpoint { get; }

    public IReadOnlyList<TerminalTab> Tabs { get; set; } = [];

    /// <summary>The terminal's hello listed <c>delivery_id</c> in <c>features</c>: it never types the same delivery twice.</summary>
    public bool SupportsDeliveryIds { get; private set; }

    /// <summary>The terminal's hello listed <c>install_update</c> in <c>features</c>: it can update itself on request.</summary>
    public bool SupportsInstallUpdate { get; private set; }

    /// <summary>The terminal's hello listed <c>turn_prompt</c> in <c>features</c>: its <c>turn_finished</c> may carry the user's prompt.</summary>
    public bool SupportsTurnPrompt { get; private set; }

    /// <summary>The version the terminal's hello reported, when it passed <see cref="BridgeRules.IsValidVersion"/>.</summary>
    public string? Version { get; private set; }

    /// <summary>Completes when the bridge closes the connection or sends something that breaks the protocol.</summary>
    public Task Completion => _reader;

    /// <summary>Connects, says hello and reads the initial tab list. Throws when any step fails.</summary>
    public static async Task<BridgeClient> ConnectAsync(BridgeEndpoint endpoint, Func<BridgeClient, JsonObject, Task> onEvent, CancellationToken ct)
    {
        // Loopback only, whatever the file says: the bridge never listens elsewhere, and the token must not leave the machine.
        var socket = new TcpClient(AddressFamily.InterNetwork);
        BridgeClient? client = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HelloTimeout);
            await socket.ConnectAsync(IPAddress.Loopback, endpoint.Port, timeout.Token);
            client = new BridgeClient(endpoint, socket, onEvent);
            await client.WriteAsync(new JsonObject
            {
                ["type"] = "hello", ["token"] = endpoint.Token, ["client"] = "maiordomus-agent", ["protocol"] = 1,
                ["features"] = new JsonArray([.. ClientFeatures.Select(f => (JsonNode)f)]),
            }, timeout.Token);
            var hello = await client.ReadObjectAsync(timeout.Token);
            if (hello is null || hello["type"]?.GetValue<string>() != "hello")
            {
                throw new IOException("The terminal refused the bridge hello.");
            }

            client.SupportsDeliveryIds = HasFeature(hello, "delivery_id");
            client.SupportsInstallUpdate = HasFeature(hello, "install_update");
            client.SupportsTurnPrompt = HasFeature(hello, "turn_prompt");
            client.Version = BridgeRules.VersionOrNull(Str(hello, "version"));
            client._reader = client.ReadLoopAsync();
            var list = await client.RequestAsync(new JsonObject { ["type"] = "list" }, HelloTimeout, ct);
            client.Tabs = list["ok"]?.GetValue<bool>() == true && list["result"]?["tabs"] is JsonArray tabs ? ParseTabs(tabs) : [];
            return client;
        }
        catch
        {
            if (client is not null)
            {
                await client.DisposeAsync();
            }
            else
            {
                socket.Dispose();
            }

            throw;
        }
    }

    /// <summary>Sends a request and waits for its response; throws <see cref="TimeoutException"/> when none arrives in time.</summary>
    public async Task<JsonObject> RequestAsync(JsonObject request, TimeSpan timeout, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var response = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = response;
        try
        {
            request["id"] = id;
            await WriteAsync(request, ct);
            return await response.Task.WaitAsync(timeout, ct);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Tabs as the agent forwards them: valid ids only, no duplicates, lengths cut (working directory included), session id dropped.</summary>
    public static IReadOnlyList<TerminalTab> ParseTabs(JsonArray tabs)
    {
        var result = new List<TerminalTab>();
        foreach (var item in tabs)
        {
            if (result.Count == BridgeRules.MaxTabs)
            {
                break;
            }

            if (item is not JsonObject tab || Str(tab, "tabId") is not { } tabId || !BridgeRules.IsValidTabId(tabId) || result.Any(t => t.TabId == tabId))
            {
                continue;
            }

            var claude = tab["claude"] as JsonObject;
            var state = claude is null ? null : Str(claude, "state");
            var reason = claude is null ? null : BridgeRules.Clean(Str(claude, "reason"), BridgeRules.MaxReasonLength);
            var cwd = BridgeRules.Clean(Str(tab, "cwd"), BridgeRules.MaxPathLength);
            result.Add(new TerminalTab(
                tabId,
                BridgeRules.Clean(Str(tab, "title"), BridgeRules.MaxTitleLength),
                state is not null && BridgeRules.States.Contains(state) ? state : "none",
                Bool(tab, "focused"),
                Bool(tab, "remote"),
                string.IsNullOrEmpty(reason) ? null : reason,
                cwd.Length == 0 ? null : cwd));
        }

        return result;
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (await ReadObjectAsync(_stop.Token) is { } message)
            {
                if (message["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var id))
                {
                    if (_pending.TryGetValue(id, out var waiter))
                    {
                        waiter.TrySetResult(message);
                    }
                }
                else
                {
                    await _onEvent(this, message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException or JsonException)
        {
            // The terminal went away or broke the protocol; the manager drops this client.
        }
        finally
        {
            foreach (var waiter in _pending.Values)
            {
                waiter.TrySetException(new IOException("The terminal closed the bridge connection."));
            }
        }
    }

    /// <summary>Reads one line as a JSON object; null at end of stream. A line over 1 MiB or not an object breaks the connection.</summary>
    private async Task<JsonObject?> ReadObjectAsync(CancellationToken ct)
    {
        var line = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            if (await _input.ReadAsync(one, ct) == 0)
            {
                return null;
            }

            if (one[0] == (byte)'\n')
            {
                break;
            }

            line.WriteByte(one[0]);
            if (line.Length > MaxLineBytes)
            {
                throw new IOException("The terminal sent a line longer than the protocol allows.");
            }
        }

        return JsonNode.Parse(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length)) as JsonObject
            ?? throw new JsonException("Bridge lines must be JSON objects.");
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(Json) + "\n");
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream.WriteAsync(bytes, ct);
            await _stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Only the first 16 entries of <c>features</c> count, each at most 64 characters (the protocol's limits).</summary>
    private static bool HasFeature(JsonObject hello, string feature) =>
        hello["features"] is JsonArray features
        && features.Take(16).Any(f => f is JsonValue value && value.TryGetValue<string>(out var name) && name is { Length: <= 64 } && name == feature);

    private static bool Bool(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    public static string? Str(JsonObject root, string name) =>
        root[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _socket.Dispose();
        try
        {
            await _reader;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
        _writeLock.Dispose();
    }
}
