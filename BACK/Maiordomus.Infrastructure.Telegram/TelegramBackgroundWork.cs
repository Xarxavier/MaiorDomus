namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// Runs bot work that must not hold up the update path (updates are handled one at a time) and keeps track of
/// it, so tests can wait for it with <see cref="WhenIdleAsync"/> instead of polling. The work handles its own errors.
/// </summary>
public sealed class TelegramBackgroundWork
{
    private readonly Lock _gate = new();
    private readonly List<Task> _running = [];

    public void Run(Func<Task> work)
    {
        var task = Task.Run(work);
        lock (_gate)
        {
            _running.RemoveAll(t => t.IsCompleted);
            _running.Add(task);
        }
    }

    /// <summary>Completes once every piece of work started so far has finished.</summary>
    public Task WhenIdleAsync()
    {
        lock (_gate)
        {
            return Task.WhenAll(_running.ToArray());
        }
    }
}
