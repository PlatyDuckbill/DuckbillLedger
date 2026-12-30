using System.Collections.Immutable;
using Dalamud.Utility;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DuckbillLedger.Plugin.Capture;

/// <summary>Framework-only named readbacks. No dye/partial-set bit decoder, game request or mutation.
/// Native spans/pointers expire here; only immutable actual ownership values may reach a worker.</summary>
internal sealed unsafe class CharacterDresserReader
{
    private uint[]? previousItems;
    private byte[]? previous0, previous1;
    private ImmutableArray<InventoryValue> stored;
    private bool previousHasSets;
    public void Reset() { previousItems = null; previous0 = previous1 = null; stored = default; previousHasSets = false; }
    public ImmutableArray<InventoryValue> Read(DresserReadbackContract? contract)
    {
        if (contract is null || !contract.IsValid || MirageManager.Addresses.Instance.Value == 0) return Unavailable();
        var manager = MirageManager.Instance();
        if (manager == null || !manager->PrismBoxLoaded || manager->PrismBoxItemIds.Length != CharacterDresserProjector.Slots ||
            manager->PrismBoxStain0Ids.Length != CharacterDresserProjector.Slots || manager->PrismBoxStain1Ids.Length != CharacterDresserProjector.Slots)
            return Unavailable();
        var items = manager->PrismBoxItemIds.ToArray();
        var raw0 = manager->PrismBoxStain0Ids.ToArray(); var raw1 = manager->PrismBoxStain1Ids.ToArray();
        // A partial set's ownership is refreshed by the named getter every read. Raw dye-byte
        // equality is never used as the only evidence for its unlocked pieces.
        var unchanged = !previousHasSets && previousItems is not null && items.AsSpan().SequenceEqual(previousItems) &&
            raw0.AsSpan().SequenceEqual(previous0) && raw1.AsSpan().SequenceEqual(previous1);
        var result = stored;
        var hasSets = false;
        if (!unchanged)
        {
            var slots = ImmutableArray.CreateBuilder<DresserSlotCopy>(CharacterDresserProjector.Slots);
            for (var i = 0; i < items.Length; i++)
            {
                if (items[i] == 0) { slots.Add(new(i, null)); continue; }
                var (id, kind) = ItemUtil.GetBaseId(items[i]);
                if (id <= 1 || kind is not (ItemKind.Normal or ItemKind.Hq)) return Unavailable();
                ImmutableArray<bool> unlocked = default;
                if (contract.Sets.ContainsKey(id))
                {
                    hasSets = true;
                    if (kind == ItemKind.Hq || MirageManager.Addresses.IsSetSlotUnlocked.Value == 0) return Unavailable();
                    var bits = ImmutableArray.CreateBuilder<bool>(CharacterDresserProjector.PartsPerSet);
                    for (var part = 0; part < CharacterDresserProjector.PartsPerSet; part++) bits.Add(manager->IsSetSlotUnlocked((uint)i, part));
                    unlocked = bits.MoveToImmutable();
                }
                slots.Add(new(i, new(AssetNamespace.Item, id, kind == ItemKind.Hq), unlocked));
            }
            result = DresserReadbackAdmission.Accept(contract, slots.MoveToImmutable());
            if (result.IsDefault) return Unavailable();
        }
        if (!manager->PrismBoxLoaded || !items.AsSpan().SequenceEqual(manager->PrismBoxItemIds) ||
            !raw0.AsSpan().SequenceEqual(manager->PrismBoxStain0Ids) || !raw1.AsSpan().SequenceEqual(manager->PrismBoxStain1Ids)) return Unavailable();
        previousItems = items; previous0 = raw0; previous1 = raw1; stored = result; previousHasSets = hasSets;
        return result;
    }
    private ImmutableArray<InventoryValue> Unavailable() { Reset(); return default; }
}
