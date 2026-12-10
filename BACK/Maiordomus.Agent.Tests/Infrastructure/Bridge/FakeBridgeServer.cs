using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Maiordomus.Agent.Tests.Infrastructure.Bridge;

/// <summary>
/// A terminal bridge on loopback speaking docs/TERMINAL-BRIDGE.md: checks the hello token, answers
/// requests (ok by default) and pushes events to every connected client.
/// </summary>
internal sealed class FakeBridgeServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<StreamWriter> _clients = [];
    private readonly List<TcpClient> _sockets = [];
    private readonly Task _accept;

    public FakeBridgeServer(string token, params object[] tabs)
    {
        Token = token;
        Tabs = [.. tabs];
        _listener.Start();
        _accept = AcceptAsync();
    }

    public string Token { get; }
    public List<object> Tabs { get; set; }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public List<JsonElement> Requests { get; } = [];
    public int Hellos { get; private set; }

    /// <summary>Every accepted hello the client sent, as received.</summary>
    public List<JsonElement> ClientHellos { get; } = [];
    public int RejectedHellos { get; private set; }

    /// <summary>Error code to answer write requests with; null answers ok.</summary>
    public string? FailWith { get; set; }

    /// <summary>Tab id an <c>open_tab</c> request answers with.</summary>
    public string OpenedTabId { get; set; } = "9-1";

    /// <summary>The version the hello reports.</summary>
    public string Version { get; set; } = "1.0.0";

    /// <summary>The whole response (without <c>id</c>) to <c>install_update</c>: <c>{ ok, result }</c> or <c>{ ok, error }</c>.</summary>
    public object InstallUpdateResponse { get; set; } =
        new { ok = true, result = new { status = "installing", from = "1.0.0", to = "1.1.0", restart = "auto" } };

    /// <summary>When true an <c>install_update</c> request closes the connection instead of being answered (a restart before the answer).</summary>
    public bool DropOnInstallUpdate { get; set; }

    /// <summary>What <c>last_reply</c> answers.</summary>
    public string LastReplyText { get; set; } = "The last reply.";

    private int _openClients;

    /// <summary>Client connections being served (after a successful hello) that the client has not closed.</summary>
    public int OpenClients => Volatile.Read(ref _openClients);

    /// <summary>What the hello advertises in <c>features</c>; none when null.</summary>
    public string[]? Features { get; set; }

    /// <summary>When true requests get no response at all (to test the agent's timeout).</summary>
    public bool Silent { get; set; }

    public static object Tab(string tabId, string title = "api", string state = "idle", bool remote = true) =>
        new { tabId, title, cwd = "/work/" + title, focused = false, claude = new { state, sessionId = (string?)null, since = (string?)null, reason = (string?)null }, remote };

    /// <summary>Writes the discovery file a real terminal would, pointing at this server.</summary>
    public string WriteDiscoveryFile(string directory, int pid, string? token = null)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{pid}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { protocol = 1, app = "fake-terminal", pid, port = Port, token = token ?? Token, started = "2026-01-01T10:00:00Z" }));
        return path;
    }

    public async Task PushAsync(object evt)
    {
        var line = JsonSerializer.Serialize(evt);
        StreamWriter[] clients;
        lock (_clients)
        {
            clients = [.. _clients];
        }

        foreach (var client in clients)
        {
            await client.WriteLineAsync(line);
        }
    }

    public async Task WaitForRequestAsync(Func<JsonElement, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            lock (Requests)
            {
                if (Requests.Any(predicate))
                {
                    return;
                }
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Expected bridge request did not arrive.");
    }

    /// <summary>Drops every client connection, as a terminal that crashed would.</summary>
    public void DropClients()
    {
        lock (_clients)
        {
            foreach (var socket in _sockets)
            {
                socket.Dispose();
            }

            _sockets.Clear();
            _clients.Clear();
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var socket = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(socket);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient socket)
    {
        var counted = false;
        try
        {
            var stream = socket.GetStream();
            var reader = new StreamReader(stream, Encoding.UTF8);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var hello = JsonDocument.Parse(await reader.ReadLineAsync(_stop.Token) ?? "{}").RootElement;
            if (!hello.TryGetProperty("token", out var token) || token.GetString() != Token || hello.GetProperty("type").GetString() != "hello")
            {
                RejectedHellos++;
                socket.Dispose();
                return;
            }

            Hellos++;
            lock (ClientHellos)
            {
                ClientHellos.Add(hello.Clone());
            }

            Interlocked.Increment(ref _openClients);
            counted = true;
            await writer.WriteLineAsync(Features is { } features
                ? JsonSerializer.Serialize(new { type = "hello", app = "fake-terminal", version = Version, protocol = 1, machine = "box", features })
                : JsonSerializer.Serialize(new { type = "hello", app = "fake-terminal", version = Version, protocol = 1, machine = "box" }));
            lock (_clients)
            {
                _clients.Add(writer);
                _sockets.Add(socket);
            }

            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                var request = JsonDocument.Parse(line).RootElement.Clone();
                lock (Requests)
                {
                    Requests.Add(request);
                }

                if (Silent)
                {
                    continue;
                }

                var id = request.GetProperty("id").GetInt32();
                var type = request.GetProperty("type").GetString();
                if (type == "install_update" && DropOnInstallUpdate)
                {
                    DropClients();
                    return;
                }

                if (type == "install_update")
                {
                    var answer = JsonSerializer.SerializeToNode(InstallUpdateResponse)!.AsObject();
                    answer["id"] = id;
                    await writer.WriteLineAsync(answer.ToJsonString());
                    continue;
                }

                object response = type == "list"
                    ? new { id, ok = true, result = new { tabs = Tabs } }
                    : FailWith is { } error ? new { id, ok = false, error }
                    : type == "open_tab" ? new { id, ok = true, result = (object)new { tabId = OpenedTabId } }
                    : type == "last_reply" ? new { id, ok = true, result = (object)new { text = LastReplyText, at = "2026-01-01T10:00:00Z" } }
                    : new { id, ok = true, result = new { } };
                await writer.WriteLineAsync(JsonSerializer.Serialize(response));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            if (counted)
            {
                Interlocked.Decrement(ref _openClients);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        DropClients();
        await _accept;
        _stop.Dispose();
    }
}
