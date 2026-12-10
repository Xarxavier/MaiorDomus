namespace Maiordomus.Agent.Application;

/// <summary>
/// Prompt ids this agent is running or has answered, so a prompt the server sends twice runs once.
/// Only answered ids are remembered past a session, and only the last <see cref="Capacity"/> of them:
/// a prompt whose reply could not be sent is forgotten, so the server's resend runs it again.
/// </summary>
internal sealed class RecentPrompts
{
    public const int Capacity = 256;

    private readonly HashSet<string> _running = new(StringComparer.Ordinal);
    private readonly HashSet<string> _answered = new(StringComparer.Ordinal);
    private readonly Queue<string> _answeredOrder = new();
    private readonly Lock _gate = new();

    /// <summary>False when the id is already running, queued or answered.</summary>
    public bool TryBegin(string id)
    {
        lock (_gate)
        {
            return !_answered.Contains(id) && _running.Add(id);
        }
    }

    public void Answered(string id)
    {
        lock (_gate)
        {
            if (!_running.Remove(id) || !_answered.Add(id))
            {
                return;
            }

            _answeredOrder.Enqueue(id);
            if (_answeredOrder.Count > Capacity)
            {
                _answered.Remove(_answeredOrder.Dequeue());
            }
        }
    }

    /// <summary>
    /// Forgets a running id that was not answered but handed back to the server (a missing session, see
    /// <see cref="PromptProcessor"/>): the server sends it again, and that resend must run.
    /// </summary>
    public void Forget(string id)
    {
        lock (_gate)
        {
            _running.Remove(id);
        }
    }

    /// <summary>Forgets every id still running or queued: the session ended before answering them.</summary>
    public void ForgetUnanswered()
    {
        lock (_gate)
        {
            _running.Clear();
        }
    }
}
