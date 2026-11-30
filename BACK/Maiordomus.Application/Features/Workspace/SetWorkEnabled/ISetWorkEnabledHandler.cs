namespace Maiordomus.Application.Features.Workspace.SetWorkEnabled;

public interface ISetWorkEnabledHandler
{
    /// <summary>
    /// Turns the user's Work mode machinery on or off for all their machines. Turning it off also switches
    /// the chat back to Assistant mode, keeping the machine and tab for when it comes back on. Refused
    /// (nothing stored, <see cref="SetWorkEnabledResponse.Asleep"/>) while the assistant is asleep.
    /// </summary>
    Task<SetWorkEnabledResponse> ExecuteAsync(CancellationToken ct, SetWorkEnabledRequest request);
}
