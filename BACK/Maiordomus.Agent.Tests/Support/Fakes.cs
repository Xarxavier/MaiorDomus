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

internal sealed class FakeAgentConnection : IAgentConnection
{
    public List<AgentFrame> Sent { get; } = [];

    public Task SendAsync(AgentFrame frame, CancellationToken ct)
    {
        lock (Sent)
        {
            Sent.Add(frame);
        }

        return Task.CompletedTask;
    }
}
