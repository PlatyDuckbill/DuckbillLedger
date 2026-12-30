using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of the character's chocobo saddlebag. The game loads it when it is opened. No request, write or hook, and no pointer escapes.</summary>
internal static unsafe class SaddlebagReader
{
    /// <summary>Null: not loaded. The two bags of the paid extension are read only when the game loaded them.</summary>
    public static StoreContents? TryRead()
    {
        if (InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0) return null;
        var manager = InventoryManager.Instance(); if (manager is null) return null;
        var parts = 0; var values = new List<InventoryValue>();
        Add(InventoryType.SaddleBag1, 1); Add(InventoryType.SaddleBag2, 2); Add(InventoryType.PremiumSaddleBag1, 4); Add(InventoryType.PremiumSaddleBag2, 8);
        void Add(InventoryType type, int part) { if (RetainerHoldingsReader.Contents(manager, type) is { IsDefault: false } bag) { parts |= part; values.AddRange(bag); } }
        return (parts & 3) == 3 ? new(parts, RetainerHoldingsReader.Count(values)) : null;
    }
}
