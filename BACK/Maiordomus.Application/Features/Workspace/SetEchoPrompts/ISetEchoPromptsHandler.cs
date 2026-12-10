namespace Maiordomus.Application.Features.Workspace.SetEchoPrompts;

public interface ISetEchoPromptsHandler
{
    /// <summary>
    /// Stores whether the user's own prompts, typed at the computer in a terminal tab, are shown in chat before Claude's reply
    /// (<c>/echo on</c>, <c>/echo off</c>). On by default; the rest of the user's selection is left as it is.
    /// </summary>
    Task<SetEchoPromptsResponse> ExecuteAsync(CancellationToken ct, SetEchoPromptsRequest request);
}
