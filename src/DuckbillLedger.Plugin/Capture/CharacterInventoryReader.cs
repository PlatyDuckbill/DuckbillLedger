using System.Collections.Immutable;
using Dalamud.Utility;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace DuckbillLedger.Plugin.Capture;

internal sealed record CharacterInventoryReadResult(CharacterInventoryFrame Frame, ReadbackDiagnostics Diagnostics);

/// <summary>Framework-only reads of named ClientStructs contracts. Only physical current-character
/// rows are accepted; no pointer, SDK view, symbolic link or virtual call escapes this method.</summary>
internal sealed unsafe class CharacterInventoryReader
{
    public CharacterInventoryReadResult Read(ImmutableHashSet<uint>? supportedCurrencies = null, ImmutableDictionary<uint, int>? tomestoneSlots = null,
        EquipmentReadbackContract? supportedEquipment = null)
    {
        if (InventoryManager.Addresses.Instance.Value == 0 || InventoryManager.Addresses.GetInventoryContainer.Value == 0)
            return Unavailable(supportedCurrencies, ReadbackIssue.AddressUnavailable);
        var manager = InventoryManager.Instance();
        if (manager is null) return Unavailable(supportedCurrencies, ReadbackIssue.ContainerMissing);
        var bags = ReadBags(manager); var gil = ReadGil(manager);
        var crystals = ReadPhysical(manager, InventoryType.Crystals, CharacterInventoryProjector.CrystalSlots, true);
        var equipped = ReadPhysical(manager, InventoryType.EquippedItems, CharacterInventoryProjector.MaximumEquippedSlots, false);
        var armoury = ReadArmoury(manager); var currencies = ReadCurrencies(manager, supportedCurrencies, tomestoneSlots);
        var keyItems = ReadKeyItems(manager, out var keyIssue);
        var equipmentViews = ImmutableArray.CreateBuilder<EquipmentContainerSnapshot>(EquipmentObservation.Containers.Length);
        foreach (var type in EquipmentObservation.Containers)
        {
            var view = type == EquipmentObservation.Container ? equipped : type < 4 ? bags?.FirstOrDefault(bag => bag.Container == type) :
                armoury.IsDefault ? null : armoury.FirstOrDefault(bag => bag.Container == type);
            equipmentViews.Add(new(type, ReadEquipmentAttributes(manager, view, type, supportedEquipment)));
        }
        var equipmentSlots = equipmentViews.First(view => view.Container == EquipmentObservation.Container).Slots;
        return new(new(bags, gil, crystals, equipped, armoury, currencies.Values, keyItems, equipmentSlots, equipmentViews.MoveToImmutable()), new(keyIssue, currencies.Wallets));
    }

    private static ImmutableArray<EquipmentSlotSnapshot> ReadEquipmentAttributes(InventoryManager* manager, CharacterBag? view, int type, EquipmentReadbackContract? contract)
    {
        if (view is null || contract is null || view.Container != type || EquipmentObservation.MaximumSlotsFor(type) == 0) return default;
        var container = manager->GetInventoryContainer((InventoryType)type);
        if (!Ready(container, type, EquipmentObservation.MaximumSlotsFor(type)) || container->Size != view.Slots.Length ||
            type == EquipmentObservation.Container && (int)InventoryType.EquippedItems != EquipmentObservation.Container ||
            type >= 3000 && !ArmouryMappingMatches) return default;
        var result = ImmutableArray.CreateBuilder<EquipmentSlotSnapshot>(container->Size);
        for (var slot = 0; slot < container->Size; slot++)
        {
            // Copy the physical row before exposing its managed inline-array spans. Never keep
            // a pointer, wrapper, native Span or creator ID beyond this Framework read.
            var item = container->Items[slot]; var quantity = view.Slots[slot];
            if (item.IsSymbolic || (int)item.Container != type || item.Slot != slot || item.Quantity != quantity.Quantity ||
                item.ItemId != (quantity.IsEmpty ? 0 : quantity.Asset.Id) || ((byte)item.Flags & ~15) != 0) return default;
            if (quantity.IsEmpty) { result.Add(new(slot, null, null)); continue; }
            if (((item.Flags & InventoryItem.ItemFlags.HighQuality) != 0) != quantity.Asset.IsHq ||
                ((item.Flags & InventoryItem.ItemFlags.Collectable) != 0) != quantity.Asset.IsCollectable ||
                quantity.Asset.IsCollectable && quantity.Asset.Collectability != item.SpiritbondOrCollectability) return default;
            if (!contract.Gear.Contains(item.ItemId)) { result.Add(new(slot, null, null, IsNonEquipment: true)); continue; }
            EquipmentAttributes? attributes = null;
            if (item.Quantity == 1 && !quantity.Asset.IsCollectable && item.Materia.Length == 5 && item.MateriaGrades.Length == 5 && item.Stains.Length == 2)
            {
                // Some non-meldable wearable items repurpose materia storage as dates. A named
                // static positive slot count is required before these arrays are interpreted.
                var materia = contract.MateriaGear.Contains(item.ItemId);
                var dyes = contract.DyeChannels.GetValueOrDefault(item.ItemId);
                var copied = new EquipmentAttributes(materia ? [.. item.Materia] : default, materia ? [.. item.MateriaGrades] : default,
                    dyes is 1 or 2 ? [.. item.Stains[..dyes]] : default, item.GlamourId);
                if (EquipmentAttributeAdmission.Accept(quantity.Asset, copied, contract)) attributes = copied;
            }
            result.Add(new(slot, quantity.Asset, attributes));
        }
        return result.MoveToImmutable();
    }

    private static CharacterInventoryReadResult Unavailable(ImmutableHashSet<uint>? supported, ReadbackIssue issue) =>
        new(new(null, null, EquipmentContainers: EquipmentObservation.Containers.Select(type => new EquipmentContainerSnapshot(type, default)).ToImmutableArray()),
            new(issue, CurrencyReadbackAdmission.Inspect(default, supported ?? [], (int)InventoryType.Currency, issue).Wallets));

    private static CharacterBag? ReadKeyItems(InventoryManager* manager, out ReadbackIssue issue)
    {
        var container = manager->GetInventoryContainer(InventoryType.KeyItems);
        issue = ContainerIssue(container, (int)InventoryType.KeyItems, CharacterKeyItemsProjector.MaximumSlots);
        if (issue != ReadbackIssue.Accepted) return null;
        var slots = ImmutableArray.CreateBuilder<InventoryValue>(container->Size);
        for (var slot = 0; slot < container->Size; slot++)
        {
            var item = container->Items[slot];
            issue = KeyItemReadbackAdmission.Physical(item.IsSymbolic, (int)item.Container, (int)InventoryType.KeyItems, item.Slot, slot, item.Quantity, (byte)item.Flags, item.ItemId);
            if (issue != ReadbackIssue.Accepted) return null;
            if (item.ItemId == 0)
            { slots.Add(default); continue; }
            var (baseId, kind) = ItemUtil.GetBaseId(item.ItemId);
            issue = KeyItemReadbackAdmission.Identity(kind == ItemKind.EventItem, baseId);
            if (issue != ReadbackIssue.Accepted) return null;
            slots.Add(new(new(AssetNamespace.EventItem, baseId), item.Quantity));
        }
        return new((int)InventoryType.KeyItems, slots.MoveToImmutable());
    }

    private static CurrencyReadReport ReadCurrencies(InventoryManager* manager, ImmutableHashSet<uint>? supported, ImmutableDictionary<uint, int>? tomestoneSlots)
    {
        if (supported is null || supported.Count == 0) return CurrencyReadbackAdmission.Inspect(default, supported ?? [], (int)InventoryType.Currency);
        var container = manager->GetInventoryContainer(InventoryType.Currency);
        var issue = ContainerIssue(container, (int)InventoryType.Currency, 1000);
        if (issue != ReadbackIssue.Accepted) return CurrencyReadbackAdmission.Inspect(default, supported, (int)InventoryType.Currency, issue);
        var copied = ImmutableArray.CreateBuilder<CurrencyReadback>(supported.Count);
        var queried = new HashSet<uint>();
        for (var slot = 0; slot < container->Size; slot++)
        {
            var row = container->Items[slot];
            if (!supported.Contains(row.ItemId)) continue;
            var valid = !row.IsSymbolic && row.Container == InventoryType.Currency && row.Slot == slot && row.Quantity >= 0 && row.Flags == 0;
            var expected = valid && queried.Add(row.ItemId) ? ReadCurrencyAmount(manager, row.ItemId) : null;
            // A missing physical row or unavailable getter is unknown, even when a getter would return zero.
            var expectedSlot = tomestoneSlots is not null && tomestoneSlots.TryGetValue(row.ItemId, out var mapped) ? (int?)mapped : null;
            copied.Add(new(row.ItemId, row.Quantity, (int)row.Container, row.Slot, slot, row.IsSymbolic, (byte)row.Flags, expected, expectedSlot));
        }
        return CurrencyReadbackAdmission.Inspect(copied.ToImmutable(), supported, (int)InventoryType.Currency);
    }

    private static uint? ReadCurrencyAmount(InventoryManager* manager, uint id) => id switch
    {
        >= 20 and <= 22 when InventoryManager.Addresses.GetCompanySeals.Value != 0 => manager->GetCompanySeals((byte)(id - 19)),
        25 when InventoryManager.Addresses.GetWolfMarks.Value != 0 => manager->GetWolfMarks(),
        27 when InventoryManager.Addresses.GetAlliedSeals.Value != 0 => manager->GetAlliedSeals(),
        28 or 47 or 48 or 49 when InventoryManager.Addresses.GetTomestoneCount.Value != 0 => manager->GetTomestoneCount(id),
        29 when InventoryManager.Addresses.GetGoldSaucerCoin.Value != 0 => manager->GetGoldSaucerCoin(),
        _ => null,
    };

    private static readonly InventoryType[] ArmouryTypes = [InventoryType.ArmoryOffHand, InventoryType.ArmoryHead,
        InventoryType.ArmoryBody, InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar, InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
        InventoryType.ArmorySoulCrystal, InventoryType.ArmoryMainHand];
    private static readonly bool ArmouryMappingMatches = ArmouryTypes.Select(t => (int)t).Order().SequenceEqual(CharacterArmouryProjector.Containers);

    private static ImmutableArray<CharacterBag> ReadArmoury(InventoryManager* manager)
    {
        if (!ArmouryMappingMatches) return default;
        var result = ImmutableArray.CreateBuilder<CharacterBag>(ArmouryTypes.Length);
        foreach (var type in ArmouryTypes)
            if (ReadPhysical(manager, type, CharacterArmouryProjector.MaximumSlots, false) is { } view) result.Add(view);
        return result.ToImmutable();
    }

    private static CharacterBag? ReadPhysical(InventoryManager* manager, InventoryType type, int maximum, bool crystals)
    {
        var container = manager->GetInventoryContainer(type);
        if (!Ready(container, (int)type, maximum) || crystals && container->Size != maximum) return null;
        var slots = ImmutableArray.CreateBuilder<InventoryValue>(container->Size);
        var seen = new HashSet<uint>();
        for (var slot = 0; slot < container->Size; slot++)
        {
            var item = container->Items[slot];
            if (item.IsSymbolic || item.Container != type || item.Slot != slot || item.Quantity < 0 ||
                ((byte)item.Flags & ~15) != 0) return null;
            if (item.ItemId == 0)
            {
                if (crystals || item.Quantity != 0) return null;
                slots.Add(default); continue;
            }
            if (item.ItemId == 1 || crystals && (item.Flags != 0 || !seen.Add(item.ItemId)) || !crystals && item.Quantity != 1) return null;
            var collectable = (item.Flags & InventoryItem.ItemFlags.Collectable) != 0;
            slots.Add(new(new(AssetNamespace.Item, item.ItemId,
                (item.Flags & InventoryItem.ItemFlags.HighQuality) != 0, collectable,
                collectable ? (uint?)item.SpiritbondOrCollectability : null), item.Quantity));
        }
        return new((int)type, slots.MoveToImmutable());
    }

    private static ImmutableArray<CharacterBag>? ReadBags(InventoryManager* manager)
    {
        var bags = ImmutableArray.CreateBuilder<CharacterBag>(4);
        var total = 0;
        for (var type = 0; type < 4; type++)
        {
            var container = manager->GetInventoryContainer((InventoryType)type);
            if (!Ready(container, type, 60) || container->Size == 0) return null;
            total += container->Size;
            if (total > CharacterInventoryProjector.MaximumBagSlots) return null;
            var slots = ImmutableArray.CreateBuilder<InventoryValue>(container->Size);
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->Items[slot];
                if (item.IsSymbolic || (int)item.Container != type || item.Slot != slot || item.Quantity < 0) return null;
                if (item.ItemId == 0)
                { if (item.Quantity != 0) return null; slots.Add(default); continue; }
                // ItemId is the physical base ID; quality is in Flags, never a guessed numeric suffix.
                if (item.Quantity == 0 || ((byte)item.Flags & ~15) != 0) return null;
                var collectable = (item.Flags & InventoryItem.ItemFlags.Collectable) != 0;
                var asset = new AssetKey(AssetNamespace.Item, item.ItemId,
                    (item.Flags & InventoryItem.ItemFlags.HighQuality) != 0, collectable,
                    collectable ? (uint?)item.SpiritbondOrCollectability : null);
                slots.Add(new(asset, item.Quantity));
            }
            bags.Add(new(type, slots.MoveToImmutable()));
        }
        return bags.MoveToImmutable();
    }

    private static long? ReadGil(InventoryManager* manager)
    {
        if (InventoryManager.Addresses.GetGil.Value == 0) return null;
        var type = (int)InventoryType.Currency;
        var container = manager->GetInventoryContainer(InventoryType.Currency);
        if (!Ready(container, type, 1000)) return null;
        long? amount = null;
        for (var slot = 0; slot < container->Size; slot++)
        {
            var item = container->Items[slot];
            if (item.ItemId != 1 || item.IsSymbolic) continue;
            if ((int)item.Container != type || item.Slot != slot || item.Quantity < 0 || amount is not null) return null;
            amount = item.Quantity;
        }
        // Absence is unknown. A real item-1 row with quantity 0 is known zero.
        return amount is { } value && value == manager->GetGil() ? value : null;
    }

    private static ReadbackIssue ContainerIssue(InventoryContainer* value, int type, int maximum)
    {
        if (value is null) return ReadbackIssue.ContainerMissing;
        if ((int)value->Type != type) return ReadbackIssue.ContainerTypeMismatch;
        if (!value->IsLoaded) return ReadbackIssue.NotLoaded;
        return value->Size is > 0 && value->Size <= maximum && value->Items is not null ? ReadbackIssue.Accepted : ReadbackIssue.InvalidBounds;
    }
    private static bool Ready(InventoryContainer* value, int type, int maximum) => ContainerIssue(value, type, maximum) == ReadbackIssue.Accepted;
}
