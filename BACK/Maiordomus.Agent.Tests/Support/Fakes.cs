using Maiordomus.Agent.Application;
using Maiordomus.Agent.Protocol;

namespace Maiordomus.Agent.Tests.Support;

internal sealed class FakeClaudeRunner : IClaudeRunner
{
    private readonly Queue<Func<ClaudeRunRequest, CancellationToken, Task<ClaudeRunResult>>> _responses = new();

    public List<ClaudeRunRequest> Requests { get; } = [];

    public FakeClaudeRunner Returns(ClaudeRunResult result)
    {
        _responses.Enqueue((_, _) => Task.FromResult(result));
        return this;
    }

    public FakeClaudeRunner Runs(Func<ClaudeRunRequest, CancellationToken, Task<ClaudeRunResult>> behaviour)
    {
        _responses.Enqueue(behaviour);
        return this;
    }

    public Task<ClaudeRunResult> RunAsync(ClaudeRunRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return _responses.Count == 0
            ? Task.FromResult(ClaudeRunResult.Success("ok", "s-default"))
            : _responses.Dequeue()(request, ct);
    }
}

/// <summary>
/// Records what the agent sends. Frames arrive from bridge and timer threads while a test reads them, so <see cref="Sent"/> is
/// always a snapshot taken under the lock: a test can never enumerate the list while a send changes it.
/// </summary>
internal sealed class FakeAgentConnection : IAgentConnection
{
    private readonly List<AgentFrame> _sent = [];

    public IReadOnlyList<AgentFrame> Sent
    {
        get
        {
            lock (_sent)
            {
                return [.. _sent];
            }
        }
    }

    public void Clear()
    {
        lock (_sent)
        {
            _sent.Clear();
        }
    }

    public Task SendAsync(AgentFrame frame, CancellationToken ct)
    {
        lock (_sent)
        {
            _sent.Add(frame);
        }

        return Task.CompletedTask;
    }
}
