using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Exceptions;
using Maiordomus.Application.Features.Workspace.GetAgentState;
using Maiordomus.Application.Features.Workspace.GetSelection;
using Maiordomus.Application.Features.Workspace.SaveSelection;
using Maiordomus.Application.Features.Workspace.SetAsleep;
using Maiordomus.Application.Features.Workspace.SetWorkEnabled;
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

    private Task<SetWorkEnabledResponse> SetWorkAsync(Guid user, bool enabled) =>
        new SetWorkEnabledHandler(_db.New(), _clock).ExecuteAsync(Ct, new SetWorkEnabledRequest(user, enabled));

    private Task<SetAsleepResponse> SetAsleepAsync(Guid user, bool asleep) =>
        new SetAsleepHandler(_db.New(), _clock).ExecuteAsync(Ct, new SetAsleepRequest(user, asleep));

    private Task<GetAgentStateResponse> AgentStateAsync(Guid user) =>
        new GetAgentStateHandler(new GetSelectionHandler(_db.New())).ExecuteAsync(Ct, new GetAgentStateRequest(user));

    [Fact]
    public async Task Work_off_switches_to_assistant_mode_and_keeps_the_machine_and_tab_for_later()
    {
        await SaveAsync(Ana, WorkspaceMode.Work, "desk", "12-1");

        var off = await SetWorkAsync(Ana, enabled: false);
        var again = await SetWorkAsync(Ana, enabled: false);

        Assert.True(off.Changed);
        Assert.False(again.Changed);
        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Assistant, "desk", "12-1", WorkEnabled: false), await GetAsync(Ana));
        Assert.False((await GetAsync(Ana)).WorkOn);
        Assert.Equal(GetSelectionResponse.Default, await GetAsync(Bob));
    }

    [Fact]
    public async Task Work_on_again_and_a_save_keep_the_switch()
    {
        await SetWorkAsync(Ana, enabled: false);
        await SaveAsync(Ana, WorkspaceMode.Assistant, "desk", null);
        Assert.False((await GetAsync(Ana)).WorkEnabled);

        await SetWorkAsync(Ana, enabled: true);

        Assert.True((await GetAsync(Ana)).WorkOn);
    }

    [Fact]
    public async Task Asleep_means_work_off_and_waking_restores_the_work_switch_as_it_was()
    {
        await SaveAsync(Ana, WorkspaceMode.Work, "desk", "12-1");

        var slept = await SetAsleepAsync(Ana, asleep: true);
        var asleep = await GetAsync(Ana);
        var stateAsleep = await AgentStateAsync(Ana);
        var woken = await SetAsleepAsync(Ana, asleep: false);
        var wokenAgain = await SetAsleepAsync(Ana, asleep: false);

        Assert.True(slept.Changed);
        Assert.Equal(new GetSelectionResponse(WorkspaceMode.Assistant, "desk", "12-1", WorkEnabled: true, Asleep: true), asleep);
        Assert.False(asleep.WorkOn);
        Assert.Equal(new GetAgentStateResponse(Awake: false, WorkEnabled: false), stateAsleep);
        Assert.True(woken.Changed);
        Assert.False(wokenAgain.Changed);
        Assert.Equal(new GetAgentStateResponse(Awake: true, WorkEnabled: true), await AgentStateAsync(Ana));
    }

    [Fact]
    public async Task The_agent_state_of_a_user_who_never_chose_is_awake_with_work_on_and_follows_work_off()
    {
        Assert.Equal(new GetAgentStateResponse(true, true), await AgentStateAsync(Ana));

        await SetWorkAsync(Ana, enabled: false);

        Assert.Equal(new GetAgentStateResponse(true, false), await AgentStateAsync(Ana));
        Assert.Equal(new GetAgentStateResponse(true, true), await AgentStateAsync(Bob));
    }

    [Fact]
    public async Task Work_cannot_be_switched_while_asleep_and_nothing_is_stored()
    {
        await SetWorkAsync(Ana, enabled: false);
        await SetAsleepAsync(Ana, asleep: true);

        var refused = await SetWorkAsync(Ana, enabled: true);

        Assert.Equal(new SetWorkEnabledResponse(Changed: false, Asleep: true), refused);
        Assert.False((await GetAsync(Ana)).WorkEnabled);
    }
}
