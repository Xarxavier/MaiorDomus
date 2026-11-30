using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Common.Workspace;
using Maiordomus.Application.Features.Workspace.GetSelection;

namespace Maiordomus.Application.Features.Workspace;

/// <summary>
/// The selection applied to the machines that are really there. The stored selection only holds names;
/// this resolves them against the user's own live machine list, so a stale or forged name simply
/// selects nothing.
/// </summary>
/// <param name="Machine">The machine the chat drives: the selected one, else a sensible online one; null when none.</param>
/// <param name="Tab">The selected tab when it still exists on <paramref name="Machine"/>.</param>
/// <param name="WorkAvailable">True when Work is on and some online machine has a terminal: only then is Work mode offered.</param>
/// <param name="WorkEnabled">False after <c>/workoff</c> (or while asleep): no terminal is driven from chat.</param>
/// <param name="Asleep">True after <c>/sleep</c>, until <c>/wake</c>.</param>
public sealed record WorkspaceView(
    WorkspaceMode Mode,
    MachinePresence? Machine,
    BridgeTab? Tab,
    bool WorkAvailable,
    IReadOnlyList<MachinePresence> Machines,
    bool WorkEnabled = true,
    bool Asleep = false)
{
    public static WorkspaceView Resolve(GetSelectionResponse selection, IReadOnlyList<MachinePresence> machines)
    {
        var workAvailable = selection.WorkOn && machines.Any(m => m.Online && m.BridgeAvailable);
        var machine = machines.FirstOrDefault(m => m.Name == selection.Machine)
            ?? (selection.Mode == WorkspaceMode.Work ? machines.FirstOrDefault(m => m.Online && m.BridgeAvailable) : null)
            ?? machines.FirstOrDefault(m => m.Online);
        var tab = machine?.Tabs.FirstOrDefault(t => t.TabId == selection.TabId);
        return new WorkspaceView(selection.Mode, machine, tab, workAvailable, machines, selection.WorkOn, selection.Asleep);
    }
}
