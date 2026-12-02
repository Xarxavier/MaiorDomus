using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Workspace;

/// <summary>Projects group tabs by git remote across PCs; text for a project goes to the PC the user chose.</summary>
public class WorkspaceProjectsTests
{
    private const string Repo = "github.com/owner/repo";

    private static BridgeTab Tab(string id, string? project = Repo, bool focused = false, BridgeTabState state = BridgeTabState.Idle, string? cwd = "/srv/repo") =>
        new(id, "title-" + id, state, focused, true, null, cwd, project);

    private static MachinePresence Machine(string name, params BridgeTab[] tabs) => new(name, true, TestClock.DefaultStart, null, true, tabs);

    [Fact]
    public void The_same_remote_on_two_machines_is_one_project()
    {
        Assert.Equal(WorkspaceProjects.KeyOf("desk", Tab("1")), WorkspaceProjects.KeyOf("laptop", Tab("2")));
        Assert.Equal(Repo, WorkspaceProjects.KeyOf("desk", Tab("1")));
    }

    [Fact]
    public void Without_a_remote_the_folder_is_a_project_of_its_machine_only()
    {
        var desk = WorkspaceProjects.KeyOf("desk", Tab("1", project: null));

        Assert.Equal(desk, WorkspaceProjects.KeyOf("desk", Tab("2", project: null)));
        Assert.NotEqual(desk, WorkspaceProjects.KeyOf("laptop", Tab("1", project: null)));
        Assert.StartsWith("local:", desk);
        Assert.DoesNotContain("srv", desk);
    }

    [Fact]
    public void Without_remote_or_folder_the_tab_is_its_own_project()
    {
        Assert.NotEqual(
            WorkspaceProjects.KeyOf("desk", Tab("1", project: null, cwd: null)),
            WorkspaceProjects.KeyOf("desk", Tab("2", project: null, cwd: null)));
    }

    [Fact]
    public void A_git_project_is_titled_by_its_repository_name_and_others_by_the_tab_title()
    {
        Assert.Equal("repo", WorkspaceProjects.TitleOf(Tab("1")));
        Assert.Equal("title-1", WorkspaceProjects.TitleOf(Tab("1", project: null)));
    }

    [Fact]
    public void Projects_on_a_machine_group_its_tabs_in_order()
    {
        var machine = Machine("desk", Tab("1"), Tab("2", project: "github.com/owner/other"), Tab("3"));

        var projects = WorkspaceProjects.On(machine);

        Assert.Equal([Repo, "github.com/owner/other"], projects.Select(p => p.Key));
        Assert.Equal(["1", "3"], projects[0].Tabs.Select(t => t.TabId));
    }

    [Fact]
    public void The_chosen_machine_wins_while_it_has_the_project()
    {
        var target = WorkspaceProjects.Resolve([Machine("desk", Tab("1")), Machine("laptop", Tab("2"))], Repo, "laptop", null);

        var found = Assert.IsType<ProjectTarget.Found>(target);
        Assert.Equal(("laptop", "2"), (found.Machine.Name, found.Tab.TabId));
    }

    [Fact]
    public void Several_machines_and_no_choice_ask_the_user()
    {
        var target = WorkspaceProjects.Resolve([Machine("desk", Tab("1")), Machine("laptop", Tab("2"))], Repo, null, null);

        Assert.Equal(["desk", "laptop"], Assert.IsType<ProjectTarget.Ambiguous>(target).Machines.Select(m => m.Name));
    }

    [Fact]
    public void A_chosen_machine_without_the_project_falls_back_to_the_only_one_with_it()
    {
        var target = WorkspaceProjects.Resolve([Machine("desk"), Machine("laptop", Tab("2"))], Repo, "desk", "1");

        Assert.Equal("laptop", Assert.IsType<ProjectTarget.Found>(target).Machine.Name);
    }

    [Fact]
    public void Offline_machines_and_machines_without_a_terminal_are_not_targets()
    {
        var offline = Machine("desk", Tab("1")) with { Online = false };
        var noBridge = Machine("laptop", Tab("2")) with { BridgeAvailable = false };

        Assert.IsType<ProjectTarget.None>(WorkspaceProjects.Resolve([offline, noBridge], Repo, "desk", null));
    }

    [Fact]
    public void On_the_machine_the_last_tab_wins_then_the_focused_then_one_with_claude()
    {
        var machine = Machine("desk", Tab("1", state: BridgeTabState.None), Tab("2"), Tab("3", focused: true));

        Assert.Equal("2", Target(machine, tabId: "2"));
        Assert.Equal("3", Target(machine, tabId: "gone"));
        Assert.Equal("2", Target(Machine("desk", Tab("1", state: BridgeTabState.None), Tab("2")), tabId: null));
    }

    [Theory]
    [InlineData("github.com/owner/repo", "github.com/owner/repo")]
    [InlineData(" GitHub.com/Owner/MaiorDomus ", "github.com/owner/maiordomus")]
    [InlineData("ssh.dev.azure.com/v3/org/proj/web", "dev.azure.com/org/proj/_git/web")]
    [InlineData("vs-ssh.visualstudio.com/v3/org/proj/web", "dev.azure.com/org/proj/_git/web")]
    [InlineData("org.visualstudio.com/proj/_git/web", "dev.azure.com/org/proj/_git/web")]
    [InlineData("org.visualstudio.com/DefaultCollection/proj/_git/web", "dev.azure.com/org/proj/_git/web")]
    [InlineData("dev.azure.com/org/proj/_git/web", "dev.azure.com/org/proj/_git/web")]
    [InlineData("assistant", "assistant")]
    [InlineData("local:0123456789abcdef", "local:0123456789abcdef")]
    [InlineData("vs-ssh.visualstudio.com/proj/_git/web", "vs-ssh.visualstudio.com/proj/_git/web")]
    public void Keys_are_normalized_the_same_way_for_old_and_new_remote_forms(string key, string expected)
    {
        Assert.Equal(expected, WorkspaceProjects.NormalizeKey(key));
        Assert.Equal(expected, WorkspaceProjects.NormalizeKey(expected));
    }

    [Fact]
    public void An_old_agents_remote_form_is_the_same_project_as_the_new_one()
    {
        var oldAgent = Tab("1", project: "ssh.dev.azure.com/v3/org/proj/web");
        var newAgent = Tab("2", project: "dev.azure.com/org/proj/_git/web");

        Assert.Equal(WorkspaceProjects.KeyOf("laptop", newAgent), WorkspaceProjects.KeyOf("desk", oldAgent));
        var found = WorkspaceProjects.Resolve([Machine("desk", oldAgent)], "dev.azure.com/org/proj/_git/web", "desk", null);
        Assert.Equal("1", Assert.IsType<ProjectTarget.Found>(found).Tab.TabId);
    }

    private static string Target(MachinePresence machine, string? tabId) =>
        Assert.IsType<ProjectTarget.Found>(WorkspaceProjects.Resolve([machine], Repo, machine.Name, tabId)).Tab.TabId;
}
