using Dalamud.Plugin.Services;

namespace DuckbillLedger.Plugin.Diagnostics;

/// <summary>Resolved lazily on explicit observation start. Dalamud owns the scoped services until plugin unload.</summary>
internal sealed class ProbeServices
{
    public IGameInventory Inventory { get; }
    public IChatGui Chat { get; }

    public ProbeServices(IGameInventory inventory, IChatGui chat)
    {
        Inventory = inventory;
        Chat = chat;
    }
}
