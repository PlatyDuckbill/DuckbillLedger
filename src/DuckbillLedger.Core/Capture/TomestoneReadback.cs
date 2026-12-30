using System.Collections.Immutable;

namespace DuckbillLedger.Core.Capture;

public readonly record struct TomestoneSheetRow(uint ItemId, uint Tomestone, int Slot);

/// <summary>Static sheet relationships, not game quantities or proof of a received inventory.
/// Duplicate IDs/slots fail only the affected registered wallets.</summary>
public static class TomestoneReadback
{
    public const int MaximumRows = 128;
    public static ImmutableDictionary<uint, int> Select(ImmutableArray<TomestoneSheetRow> rows)
    {
        if (rows.IsDefault || rows.Length > MaximumRows) return ImmutableDictionary<uint, int>.Empty;
        var counts = rows.GroupBy(r => r.ItemId).ToDictionary(g => g.Key, g => g.Count());
        var slots = rows.GroupBy(r => r.Slot).ToDictionary(g => g.Key, g => g.Count());
        return rows.Where(r => CharacterCurrencyContracts.All.Any(c => c.ItemId == r.ItemId && c.Getter == CurrencyGetter.Tomestones) &&
                r.Tomestone is >= 1 and <= 4 && r.Slot is >= 0 and < 1000 && counts[r.ItemId] == 1 && slots[r.Slot] == 1)
            .ToImmutableDictionary(r => r.ItemId, r => r.Slot);
    }
}
