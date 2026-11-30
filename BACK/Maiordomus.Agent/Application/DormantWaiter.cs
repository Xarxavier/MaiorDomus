namespace Maiordomus.Agent.Application;

/// <summary>What the server says about this user's assistant, as the dormant agent sees it.</summary>
internal enum AgentStateStatus
{
    Awake,
    Asleep,

    /// <summary>401 or 403: the token was revoked or is wrong. Still polled: the user may fix it.</summary>
    Rejected,

    /// <summary>No usable answer (network down, server error, malformed body).</summary>
    Unreachable,
}

/// <param name="WorkEnabled">Only meaningful when <see cref="Status"/> is <see cref="AgentStateStatus.Awake"/>.</param>
internal sealed record AgentStateProbe(AgentStateStatus Status, bool WorkEnabled = false);

/// <summary>Asks the server whether the assistant is awake (<c>GET /api/agent/state</c>). Never throws but for cancellation.</summary>
internal interface IAgentStateSource
{
    Task<AgentStateProbe> GetAsync(CancellationToken ct);
}

/// <summary>
/// The agent while the user's assistant is asleep: no connection, no bridge, no Claude; only one state request
/// about every <see cref="PollInterval"/> (±10 % jitter, so many agents do not poll in step), whatever it answers,
/// until the server says the assistant is awake.
/// </summary>
/// <param name="random">A number in [0, 1) per poll; injected by tests, <see cref="Random.Shared"/> otherwise.</param>
internal sealed class DormantWaiter(IAgentStateSource state, TimeProvider time, Action<string>? log = null, Func<double>? random = null)
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    public const double Jitter = 0.1;

    /// <summary>The wait before the next poll: <see cref="PollInterval"/> ± <see cref="Jitter"/>.</summary>
    public static TimeSpan NextDelay(double unit) => PollInterval * (1 + Jitter * (2 * unit - 1));

    /// <summary>Waits until the assistant is awake and returns whether Work is on. Throws only when cancelled.</summary>
    public async Task<bool> WaitUntilAwakeAsync(CancellationToken ct)
    {
        var lastStatus = AgentStateStatus.Asleep;
        while (true)
        {
            await Task.Delay(NextDelay((random ?? Random.Shared.NextDouble)()), time, ct);
            var probe = await state.GetAsync(ct);
            if (probe.Status == AgentStateStatus.Awake)
            {
                return probe.WorkEnabled;
            }

            // Logged on change only: a long night would otherwise fill the log with the same line.
            if (probe.Status != lastStatus)
            {
                log?.Invoke(probe.Status switch
                {
                    AgentStateStatus.Rejected => "The server rejected the token while asleep; still checking every 30 s. Check the token.",
                    AgentStateStatus.Unreachable => "Could not reach the server while asleep; still checking every 30 s.",
                    _ => "Still asleep.",
                });
                lastStatus = probe.Status;
            }
        }
    }
}
