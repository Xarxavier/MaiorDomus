using Maiordomus.Application.Common.Entities;

namespace Maiordomus.Application.Features.Workspace.SaveSelection;

/// <summary>Replaces the whole selection: callers read it, change what the user chose and save it back.</summary>
public sealed record SaveSelectionRequest(Guid UserId, WorkspaceMode Mode, string? Machine, string? TabId);
