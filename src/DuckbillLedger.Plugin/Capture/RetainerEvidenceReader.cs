using System.Collections.Immutable;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Inventory;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only owner-keyed cache comparison. No request, write, hook or pointer escapes.
/// Neither IsRetainerCurrent nor matching physical quantities certifies a complete current receipt.</summary>
internal sealed unsafe class RetainerEvidenceReader(IGameGui gui)
{
    public (ulong Candidate, RetainerComparison Comparison) Read(ulong character)
    {
        if (character == 0 || RetainerManager.Addresses.Instance.Value == 0 ||
            InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0 ||
            ItemFinderModule.Addresses.IsRetainerCurrent.Value == 0) return (0, new(RetainerEvidenceState.Unavailable));
        var retainers = RetainerManager.Instance();
        var inventory = InventoryManager.Instance();
        if (retainers is null || inventory is null || !retainers->IsReady || retainers->MaxRetainerEntitlement > 10)
            return (0, new(RetainerEvidenceState.Unavailable));
        var candidate = retainers->LastSelectedRetainerId;
        if (candidate == 0) return (0, new(RetainerEvidenceState.NoCandidate));
        var matches = 0; uint? listedGil = null;
        foreach (ref readonly var value in retainers->Retainers)
            if (value.RetainerId == candidate) { matches++; listedGil = value.Gil; }
        if (matches != 1) return (0, new(RetainerEvidenceState.NoCandidate));
        var ui = (UIModule*)gui.GetUIModule().Address;
        if (ui is null || ui->VirtualTable is null || ui->VirtualTable->GetItemFinderModule == null)
            return (candidate, new(RetainerEvidenceState.Unavailable));
        var finder = ui->GetItemFinderModule();
        if (finder is null) return (candidate, new(RetainerEvidenceState.Unavailable));
        if (finder->CharacterContentId != character) return (candidate, new(RetainerEvidenceState.CharacterMismatch));
        if (finder->RetainerInventories.LongCount is < 0 or > 10) return (candidate, new(RetainerEvidenceState.InvalidShape));
        if (finder->RetainerInventories.LongCount == 0) return (candidate, new(RetainerEvidenceState.CacheMissing));
        if (!finder->RetainerInventories.TryGetValue(candidate, out var pointer, false) || pointer.Value is null)
            return (candidate, new(RetainerEvidenceState.CacheMissing));
        var cached = pointer.Value;
        var current = finder->IsRetainerCurrent(candidate);
        var values = ImmutableArray.CreateBuilder<InventoryValue>(RetainerEvidence.Slots);
        for (var i = 0; i < RetainerEvidence.Slots; i++)
        {
            var id = cached->ItemIds[i]; var count = cached->ItemCount[i];
            if (id == 0) { if (count != 0) return (candidate, new(RetainerEvidenceState.InvalidShape)); values.Add(default); }
            else
            {
                var (baseId, kind) = ItemUtil.GetBaseId(id);
                if (count == 0 || baseId == 0) return (candidate, new(RetainerEvidenceState.InvalidShape));
                values.Add(new(new(kind == ItemKind.EventItem ? AssetNamespace.EventItem : AssetNamespace.Item,
                    baseId, kind == ItemKind.Hq, kind == ItemKind.Collectible), count));
            }
        }
        var physical = current ? ReadPhysical(inventory) : default;
        bool? gilMatches = InventoryManager.Addresses.GetRetainerGil.Value == 0 ? null : listedGil == inventory->GetRetainerGil();
        // Revalidate owner/character/cache identity after copying. No new freshness claim follows.
        if (!retainers->IsReady || retainers->LastSelectedRetainerId != candidate || finder->CharacterContentId != character ||
            !finder->RetainerInventories.TryGetValue(candidate, out var after, false) || after.Value != cached ||
            finder->IsRetainerCurrent(candidate) != current)
            return (candidate, new(RetainerEvidenceState.ContextChanged));
        return (candidate, RetainerEvidence.Compare(character, finder->CharacterContentId, candidate, candidate,
            current, values.MoveToImmutable(), physical, gilMatches));
    }

    internal static ImmutableArray<InventoryValue> ReadPhysical(InventoryManager* manager)
    {
        var result = ImmutableArray.CreateBuilder<InventoryValue>(RetainerEvidence.Slots);
        for (var type = (int)InventoryType.RetainerPage1; type <= (int)InventoryType.RetainerPage7; type++)
        {
            var container = manager->GetInventoryContainer((InventoryType)type);
            if (container is null || (int)container->Type != type || !container->IsLoaded || container->Size is < 1 or > 60 ||
                container->Items is null || result.Count + container->Size > RetainerEvidence.Slots) return default;
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->Items[slot];
                if (item.IsSymbolic || (int)item.Container != type || item.Slot != slot || item.Quantity < 0 || ((byte)item.Flags & ~15) != 0) return default;
                if (item.ItemId == 0) { if (item.Quantity != 0) return default; result.Add(default); }
                else
                {
                    if (item.Quantity == 0) return default;
                    var collectable = (item.Flags & InventoryItem.ItemFlags.Collectable) != 0;
                    result.Add(new(new(AssetNamespace.Item, item.ItemId, (item.Flags & InventoryItem.ItemFlags.HighQuality) != 0,
                        collectable, collectable ? (uint?)item.SpiritbondOrCollectability : null), item.Quantity));
                }
            }
        }
        return result.Count == RetainerEvidence.Slots ? result.MoveToImmutable() : default;
    }
}
