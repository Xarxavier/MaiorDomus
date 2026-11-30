namespace Maiordomus.Application.Features.Workspace.SetAsleep;

public interface ISetAsleepHandler
{
    /// <summary>
    /// Puts the user's assistant to sleep or wakes it. Asleep implies Work off and Assistant mode; waking
    /// restores the Work switch as it was (<c>WorkEnabled</c> is kept).
    /// </summary>
    Task<SetAsleepResponse> ExecuteAsync(CancellationToken ct, SetAsleepRequest request);
}
