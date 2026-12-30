using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only copy of the retainer list and of the selected retainer's containers. No request, write or hook, and no pointer escapes.
/// The containers belong to the selected retainer only when they equal what the game keeps under that retainer's own ID.</summary>
internal sealed unsafe class RetainerHoldingsReader(IGameGui gui)
{
    private static readonly RetainerReading None = new(default, null);

    public RetainerReading Read(ulong character)
    {
        if (character == 0 || RetainerManager.Addresses.Instance.Value == 0) return None;
        var retainers = RetainerManager.Instance();
        if (retainers is null || !retainers->IsReady || retainers->MaxRetainerEntitlement > RetainerBook.Maximum) return None;
        var ui = (UIModule*)gui.GetUIModule().Address;
        if (ui is null || ui->VirtualTable is null || ui->VirtualTable->GetItemFinderModule == null) return None;
        var finder = ui->GetItemFinderModule();
        // The list itself does not name its character. The game's own store does.
        if (finder is null || finder->CharacterContentId != character || finder->RetainerInventories.LongCount is < 0 or > RetainerBook.Maximum) return None;
        var list = ImmutableArray.CreateBuilder<RetainerListEntry>(RetainerBook.Maximum);
        foreach (ref readonly var value in retainers->Retainers)
        {
            if (value.RetainerId == 0) continue;
            var id = value.RetainerId; var name = value.NameString ?? "";
            if (list.Any(row => row.Id == id)) return None;
            list.Add(new(id, name.Length <= RetainerStock.MaximumName ? name : name[..RetainerStock.MaximumName], value.Gil, Cached(finder, id) is not null, value.MarketItemCount));
        }
        var selected = retainers->LastSelectedRetainerId;
        var view = list.FirstOrDefault(row => row.Id == selected) is { Known: true } entry ? ReadView(finder, entry) : null;
        return !retainers->IsReady || retainers->LastSelectedRetainerId != selected || finder->CharacterContentId != character ? None : new(list.ToImmutable(), view);
    }

    /// <summary>The character's and the open retainer's gil in one frame. Two numbers, so this may be read in every frame while a retainer is open.</summary>
    public static (long Wallet, long Retainer)? ReadGil(ulong owner)
    {
        if (owner == 0 || RetainerManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.Instance.Value == 0 ||
            InventoryManager.Addresses.GetGil.Value == 0 || InventoryManager.Addresses.GetRetainerGil.Value == 0) return null;
        var retainers = RetainerManager.Instance(); var manager = InventoryManager.Instance();
        if (retainers is null || manager is null || !retainers->IsReady || retainers->LastSelectedRetainerId != owner) return null;
        return (manager->GetGil(), manager->GetRetainerGil());
    }

    /// <summary>What the open retainer has on the market, by item. Twenty slots, so this may be read in every frame while a retainer is open. Null: not loaded.</summary>
    public static Dictionary<AssetKey, long>? ReadMarket(ulong owner)
    {
        if (owner == 0 || RetainerManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0) return null;
        var retainers = RetainerManager.Instance(); var manager = InventoryManager.Instance();
        if (retainers is null || manager is null || !retainers->IsReady || retainers->LastSelectedRetainerId != owner) return null;
        var values = Contents(manager, InventoryType.RetainerMarket); return values.IsDefault ? null : Count(values);
    }

    /// <summary>What the open retainer carries, by item. Null: not loaded completely.</summary>
    public static StoreContents? ReadBags(ulong owner)
    {
        if (owner == 0 || RetainerManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0) return null;
        var retainers = RetainerManager.Instance(); var manager = InventoryManager.Instance();
        if (retainers is null || manager is null || !retainers->IsReady || retainers->LastSelectedRetainerId != owner) return null;
        var bags = RetainerEvidenceReader.ReadPhysical(manager); var crystals = Contents(manager, InventoryType.RetainerCrystals);
        return bags.IsDefault || crystals.IsDefault ? null : new(1, Count(bags.Where(value => !value.IsEmpty).Concat(crystals)));
    }

    internal static Dictionary<AssetKey, long> Count(IEnumerable<InventoryValue> values)
    { var result = new Dictionary<AssetKey, long>(); foreach (var value in values) result[value.Asset] = result.GetValueOrDefault(value.Asset) + value.Quantity; return result; }

    private static ItemFinderRetainerInventory* Cached(ItemFinderModule* finder, ulong id) =>
        finder->RetainerInventories.LongCount > 0 && finder->RetainerInventories.TryGetValue(id, out var pointer, false) ? pointer.Value : null;

    private RetainerView? ReadView(ItemFinderModule* finder, RetainerListEntry entry)
    {
        if (InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0 ||
            InventoryManager.Addresses.GetRetainerGil.Value == 0 || ItemFinderModule.Addresses.IsRetainerCurrent.Value == 0) return null;
        var manager = InventoryManager.Instance(); var cached = Cached(finder, entry.Id);
        if (manager is null || cached is null || !finder->IsRetainerCurrent(entry.Id)) return null;
        var bags = RetainerEvidenceReader.ReadPhysical(manager);
        var crystals = Contents(manager, InventoryType.RetainerCrystals); var equipped = Contents(manager, InventoryType.RetainerEquippedItems);
        if (bags.IsDefault || crystals.IsDefault || equipped.IsDefault) return null;
        long gil = manager->GetRetainerGil();

        // The store has no collectability value, no slot order that is promised and no crystal names, so only those are left out of the comparison.
        var kept = new List<(uint Item, ItemKind Kind, long Quantity)>();
        for (var i = 0; i < RetainerEvidence.Slots; i++)
            if (cached->ItemIds[i] is not 0 and var raw) { var (item, kind) = ItemUtil.GetBaseId(raw); kept.Add((item, kind, cached->ItemCount[i])); }
        var worn = new List<uint>(); foreach (var raw in cached->EquippedItemIds) if (raw != 0) worn.Add(ItemUtil.GetBaseId(raw).ItemId);
        var shards = new List<long>(); foreach (var quantity in cached->CrystalQuantities) if (quantity != 0) shards.Add(quantity);
        var matches = gil == entry.Gil &&
            Totals(kept).SequenceEqual(Totals(bags.Where(v => !v.IsEmpty).Select(v => (v.Asset.Id, v.Asset.IsCollectable ? ItemKind.Collectible : v.Asset.IsHq ? ItemKind.Hq : ItemKind.Normal, v.Quantity)))) &&
            worn.Order().SequenceEqual(equipped.Select(v => v.Asset.Id).Order()) && shards.Order().SequenceEqual(crystals.Select(v => v.Quantity).Order());

        var normal = gui.GetAddonByName("InventoryRetainer"); var large = gui.GetAddonByName("InventoryRetainerLarge");
        return new(entry.Id, matches, !normal.IsNull && normal.IsVisible || !large.IsNull && large.IsVisible, gil,
            [.. Items(RetainerPart.Bag, bags), .. Items(RetainerPart.Crystal, crystals), .. Items(RetainerPart.Equipped, equipped)]);
    }

    private static IEnumerable<(uint, ItemKind, long)> Totals(IEnumerable<(uint Item, ItemKind Kind, long Quantity)> rows) =>
        rows.GroupBy(row => (row.Item, row.Kind)).OrderBy(group => group.Key.Item).ThenBy(group => group.Key.Kind).Select(group => (group.Key.Item, group.Key.Kind, group.Sum(row => row.Quantity)));

    private static IEnumerable<RetainerItem> Items(RetainerPart part, IEnumerable<InventoryValue> values) =>
        values.Where(value => !value.IsEmpty).GroupBy(value => value.Asset).OrderBy(group => group.Key.Id).ThenBy(group => group.Key.IsHq).ThenBy(group => group.Key.Collectability)
            .Select(group => new RetainerItem(part, group.Key, group.Sum(value => value.Quantity)));

    // Default: not available. Empty: loaded, with nothing in it.
    internal static ImmutableArray<InventoryValue> Contents(InventoryManager* manager, InventoryType type)
    {
        var container = manager->GetInventoryContainer(type);
        if (container is null || container->Type != type || !container->IsLoaded || container->Size is < 1 or > 60 || container->Items is null) return default;
        var result = ImmutableArray.CreateBuilder<InventoryValue>();
        for (var slot = 0; slot < container->Size; slot++)
        {
            var item = container->Items[slot];
            if (item.IsSymbolic || item.Container != type || item.Slot != slot || item.Quantity < 0 || ((byte)item.Flags & ~15) != 0 || item.ItemId == 0 && item.Quantity != 0) return default;
            if (item.ItemId == 0 || item.Quantity == 0) continue;
            var collectable = (item.Flags & InventoryItem.ItemFlags.Collectable) != 0;
            result.Add(new(new(AssetNamespace.Item, item.ItemId, (item.Flags & InventoryItem.ItemFlags.HighQuality) != 0, collectable, collectable ? (uint?)item.SpiritbondOrCollectability : null), item.Quantity));
        }
        return result.ToImmutable();
    }
}
