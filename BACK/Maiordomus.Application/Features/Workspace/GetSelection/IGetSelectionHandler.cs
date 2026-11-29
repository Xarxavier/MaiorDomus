namespace Maiordomus.Application.Features.Workspace.GetSelection;

public interface IGetSelectionHandler
{
    /// <summary>The user's selection; Assistant mode with nothing selected when the user never chose.</summary>
    Task<GetSelectionResponse> ExecuteAsync(CancellationToken ct, GetSelectionRequest request);
}
