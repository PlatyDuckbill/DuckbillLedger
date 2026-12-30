using DuckbillLedger.Core.Capture;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of what the open repair list shows: its total price, category and count. No request, action, write or hook, and no pointer escapes.</summary>
internal static unsafe class RepairListReader
{
    public static RepairList? TryRead()
    {
        var list = AgentRepair.Instance();
        if (list is null || list->VirtualTable is null) return null;
        // While every category is repaired one after another, another window can take the place of the list.
        var every = list->RepairAutoAddonId != 0; var active = list->IsAgentActive();
        return active || every ? new(list->TotalRepairCost, active, every, (int)list->Filter, list->ShownRepairEntryAmount) : null;
    }
}
