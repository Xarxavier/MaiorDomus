using Maiordomus.Application.Common.Entities;

namespace Maiordomus.Application.Features.Workspace.GetSelection;

/// <param name="Machine">Selected machine name, or null for "any online machine".</param>
/// <param name="TabId">Selected terminal tab on <paramref name="Machine"/>, or null.</param>
/// <param name="WorkEnabled">False after <c>/workoff</c>; asleep implies Work off whatever this says (see <see cref="WorkOn"/>).</param>
/// <param name="Asleep">True after <c>/sleep</c>, until <c>/wake</c>.</param>
/// <param name="EchoPrompts">False after <c>/echo off</c>: prompts typed at the computer are not shown in chat.</param>
public sealed record GetSelectionResponse(WorkspaceMode Mode, string? Machine, string? TabId, bool WorkEnabled = true, bool Asleep = false, bool EchoPrompts = true)
{
    public static GetSelectionResponse Default { get; } = new(WorkspaceMode.Assistant, null, null);

    /// <summary>Whether Work mode machinery may run: enabled and not asleep.</summary>
    public bool WorkOn => WorkEnabled && !Asleep;
}
