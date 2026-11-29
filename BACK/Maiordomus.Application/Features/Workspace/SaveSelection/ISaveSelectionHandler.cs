namespace Maiordomus.Application.Features.Workspace.SaveSelection;

public interface ISaveSelectionHandler
{
    /// <summary>Stores the selection; <c>msnWorkspaceSelectionInvalid</c> for a malformed machine name or tab id.</summary>
    Task<SaveSelectionResponse> ExecuteAsync(CancellationToken ct, SaveSelectionRequest request);
}
