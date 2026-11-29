using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Workspace;

public class SelectionHandlersTests
{
    private static readonly Guid Ana = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly TestDb _db = new();
    private readonly TestClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task SaveAsync(Guid user, WorkspaceMode mode, string? machine, string? tab) =>
        new SaveSelectionHandler(_db.New(), _clock).ExecuteAsync(Ct, new SaveSelectionRequest(user, mode, machine, tab));

    private Task<GetSelectionResponse> GetAsync(Guid user) => new GetSelectionHandler(_db.New()).ExecuteAsync(Ct, new GetSelectionRequest(user));

    [Fact]
    public async Task A_user_who_never_chose_is_in_assistant_mode_with_nothing_selected()
    {
        Assert.Equal(GetSelectionResponse.Default, await GetAsync(Ana));
    }

    [Fact]
    public async Task The_selection_is_persisted_per_user_and_replaced_on_save()
    {
        await SaveAsync(Ana, WorkspaceMode.Work, "desk", "12-1");
        await SaveAsync(Bob, WorkspaceMode.Assistant, "laptop", null);
        await SaveAsync(Ana, WorkspaceMode.Work, "desk", "12-2");

        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Work, "desk", "12-2"), await GetAsync(Ana));
        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Assistant, "laptop", null), await GetAsync(Bob));
        var row = Assert.Single(await _db.AllAsync<WorkspaceSelection>(), s => s.UserId == Ana);
        Assert.Equal(_clock.GetUtcNow(), row.UpdatedAt);
    }

    [Theory]
    [InlineData("bad name", null)]
    [InlineData("desk", "tab/../x")]
    [InlineData("", null)]
    public async Task Malformed_names_are_refused(string? machine, string? tab)
    {
        var error = await Assert.ThrowsAsync<BusinessException>(() => SaveAsync(Ana, WorkspaceMode.Work, machine, tab));

        Assert.Equal(ErrorCodes.WorkspaceSelectionInvalid, error.Message);
        Assert.Empty(await _db.AllAsync<WorkspaceSelection>());
    }
}
