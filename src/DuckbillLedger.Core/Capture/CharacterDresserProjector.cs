using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Static named MirageStoreSetItem columns in the public SDK's 11-slot order.</summary>
public sealed class DresserReadbackContract
{
    public ImmutableHashSet<uint> Gear { get; }
    public ImmutableDictionary<uint, ImmutableArray<uint>> Sets { get; }
    public bool IsValid { get; }
    public DresserReadbackContract(ImmutableHashSet<uint> gear, ImmutableDictionary<uint, ImmutableArray<uint>> sets)
    {
        Gear = gear; Sets = sets;
        IsValid = gear is not null && sets is not null && gear.Count is > 0 and <= 65536 && sets.Count is > 0 and <= 4096 &&
            gear.All(id => id > 1) && sets.All(pair => pair.Key > 1 && !gear.Contains(pair.Key) &&
                !pair.Value.IsDefault && pair.Value.Length == CharacterDresserProjector.PartsPerSet && pair.Value.Any(id => id != 0) &&
                pair.Value.Where(id => id != 0).Distinct().Count() == pair.Value.Count(id => id != 0) &&
                pair.Value.All(id => id == 0 || gear.Contains(id)));
    }
}

public sealed record DresserSlotCopy(int Slot, AssetKey? Item, ImmutableArray<bool> UnlockedSetSlots = default);
public static class DresserReadbackAdmission
{
    /// <summary>Default result means unknown. A loaded empty 800-slot view returns an empty result.
    /// Set placeholders never count as an owned item; only explicitly unlocked mapped pieces count.</summary>
    public static ImmutableArray<InventoryValue> Accept(DresserReadbackContract contract, ImmutableArray<DresserSlotCopy> slots)
    {
        if (contract is null || !contract.IsValid || slots.IsDefault || slots.Length != CharacterDresserProjector.Slots) return default;
        var values = ImmutableArray.CreateBuilder<InventoryValue>();
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i] is not { } slot || slot.Slot != i) return default;
            if (slot.Item is not { } item)
            { if (!slot.UnlockedSetSlots.IsDefaultOrEmpty) return default; continue; }
            if (!item.IsValid || item.Namespace != AssetNamespace.Item || item.Id <= 1 || item.IsCollectable) return default;
            if (contract.Sets.TryGetValue(item.Id, out var parts))
            {
                if (item.IsHq || slot.UnlockedSetSlots.IsDefault || slot.UnlockedSetSlots.Length != CharacterDresserProjector.PartsPerSet ||
                    !slot.UnlockedSetSlots.Any(value => value)) return default;
                for (var part = 0; part < parts.Length; part++)
                {
                    if (!slot.UnlockedSetSlots[part]) continue;
                    if (parts[part] == 0) return default;
                    values.Add(new(new(AssetNamespace.Item, parts[part]), 1));
                }
            }
            else
            {
                if (!contract.Gear.Contains(item.Id) || !slot.UnlockedSetSlots.IsDefaultOrEmpty) return default;
                values.Add(new(item, 1));
            }
        }
        return values.ToImmutable();
    }
}

/// <summary>Complete last-known personal dresser quantities, including actual partial outfit pieces.
/// No dresser action, income, dye interpretation, individual item or cross-location continuity.</summary>
public sealed class CharacterDresserProjector
{
    public const string Source = "character-dresser-view/v1";
    public const int Container = 40001; // Plugin logical location, never an InventoryType.
    public const int Slots = 800, PartsPerSet = 11, MaximumOwned = Slots * PartsPerSet, MaximumChanges = MaximumOwned * 2;
    private LedgerSession session;
    private Dictionary<AssetKey, long>? previous;
    private long epoch = 1, sequence;
    private LedgerDomain Domain => new("character", session.Character.ContentId, Container);
    public void Begin(LedgerSession value)
    {
        if (!value.IsValid) throw new ArgumentException("Valid character session required.");
        session = value; previous = null; epoch = 1; sequence = 0;
    }
    public ImmutableArray<LedgerDomain> Invalidate()
    {
        var result = previous is null ? ImmutableArray<LedgerDomain>.Empty : [Domain];
        previous = null; epoch++; return result;
    }
    public CharacterProjection Project(ImmutableArray<InventoryValue> values, DateTimeOffset at, long monotonic)
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        if (monotonic < 0) throw new ArgumentOutOfRangeException(nameof(monotonic));
        if (values.IsDefault) return new(null, previous is null ? [] : Invalidate());
        if (values.Length > MaximumOwned || values.Any(value => !value.IsValid || value.IsEmpty || value.Quantity != 1 ||
            value.Asset.Namespace != AssetNamespace.Item || value.Asset.Id <= 1 || value.Asset.IsCollectable))
            throw new ArgumentException("Invalid complete dresser ownership frame.");
        var next = new Dictionary<AssetKey, long>();
        foreach (var value in values) next[value.Asset] = next.GetValueOrDefault(value.Asset) + 1;
        var keys = next.Keys.Concat(previous?.Keys ?? Enumerable.Empty<AssetKey>()).Distinct().OrderBy(LedgerKeys.Asset, StringComparer.Ordinal);
        var changes = keys.Where(key => previous is null || previous.GetValueOrDefault(key) != next.GetValueOrDefault(key)).Select(key =>
            new BalanceValue(key, "Item " + key.Id.ToString(CultureInfo.InvariantCulture), false,
                previous is null ? null : previous.GetValueOrDefault(key), next.GetValueOrDefault(key))).ToImmutableArray();
        if (previous is not null && changes.IsEmpty) return new(null, []);
        var envelope = new CaptureEnvelope(session.Character, new(session.Id, Source, ++sequence), at, monotonic, Source,
            "PlayerDresser; PrismBoxLoaded; complete800slot read; named IsSetSlotUnlocked + static11columns; partial outfit pieces only; cached last-known; no receipt/action/income inference",
            [new(Domain, epoch, previous is null, true, changes)], []);
        if (!envelope.IsValid) throw new InvalidOperationException("Dresser observation exceeded ledger contract.");
        previous = next; return new(envelope, []);
    }
    public static bool ValidEnvelope(CaptureEnvelope envelope) => envelope.ContractVersion == Source && envelope.Equipment is null &&
        envelope.Flows.IsEmpty && envelope.Updates.Length == 1 && envelope.Updates[0] is { } update && update.Verified &&
        update.Domain == new LedgerDomain("character", envelope.Character.ContentId, Container) && !update.Values.IsDefault &&
        update.Values.All(value => value is not null && value.Asset.Namespace == AssetNamespace.Item && value.Asset.Id > 1 && !value.Asset.IsCollectable &&
            !value.IsCurrency && value.Before is null or >= 0 and <= Slots && value.After is >= 0 and <= Slots) &&
        update.Values.Sum(value => value.Before ?? 0) <= MaximumOwned && update.Values.Sum(value => value.After) <= MaximumOwned;
}
