using Maiordomus.Application.Common.Entities;

namespace Maiordomus.Application.Features.Workspace.GetSelection;

/// <param name="Machine">Selected machine name, or null for "any online machine".</param>
/// <param name="TabId">Selected terminal tab on <paramref name="Machine"/>, or null.</param>
public sealed record GetSelectionResponse(WorkspaceMode Mode, string? Machine, string? TabId)
{
    public static GetSelectionResponse Default { get; } = new(WorkspaceMode.Assistant, null, null);
}
