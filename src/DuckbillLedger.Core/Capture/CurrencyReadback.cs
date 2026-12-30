using System.Collections.Immutable;
using DuckbillLedger.Core.Inventory;

namespace DuckbillLedger.Core.Capture;

/// <summary>Primitive copies only; the named getter value is null when unavailable. ReadIndex is
/// the copied container position, Slot is the physical row's own slot label.</summary>
public readonly record struct CurrencyReadback(uint ItemId, long Quantity, int Container, int Slot, int ReadIndex,
    bool Symbolic, byte Flags, uint? NamedAmount, int? ExpectedSlot = null);

public static class CurrencyReadbackAdmission
{
    public static ImmutableArray<InventoryValue> Select(ImmutableArray<CurrencyReadback> rows, IReadOnlySet<uint> supported, int physicalContainer)
        => Inspect(rows, supported, physicalContainer).Values;

    public static CurrencyReadReport Inspect(ImmutableArray<CurrencyReadback> rows, IReadOnlySet<uint> supported, int physicalContainer,
        ReadbackIssue unavailable = ReadbackIssue.ContainerMissing)
    {
        ArgumentNullException.ThrowIfNull(supported);
        if (physicalContainer < 0) throw new ArgumentException("Invalid currency container.");
        if (rows.IsDefault && (!Enum.IsDefined(unavailable) || unavailable == ReadbackIssue.Accepted)) throw new ArgumentException("Unavailable rows cannot report successful readback.");
        if (!rows.IsDefault && rows.Length > 1000) throw new ArgumentException("Invalid currency view capacity.");
        var values = ImmutableArray.CreateBuilder<InventoryValue>();
        var statuses = ImmutableArray.CreateBuilder<CurrencyReadStatus>();
        var seen = new Dictionary<uint, (int Count, bool Symbolic, CurrencyReadback First)>();
        if (!rows.IsDefault)
            foreach (var row in rows)
            {
                if (!supported.Contains(row.ItemId) || !CharacterCurrencyContracts.IsSupported(row.ItemId)) continue;
                seen.TryGetValue(row.ItemId, out var item);
                if (row.Symbolic) item.Symbolic = true;
                else { item.Count++; if (item.Count == 1) item.First = row; }
                seen[row.ItemId] = item;
            }
        foreach (var contract in CharacterCurrencyContracts.All.OrderBy(c => c.ItemId))
        {
            ReadbackIssue issue;
            if (!supported.Contains(contract.ItemId)) issue = ReadbackIssue.ContractUnavailable;
            else if (rows.IsDefault) issue = unavailable;
            else
            {
                // Symbolic references are excluded before physical duplicate detection, as in v28.
                seen.TryGetValue(contract.ItemId, out var item);
                if (item.Count == 0) issue = item.Symbolic ? ReadbackIssue.SymbolicRow : ReadbackIssue.MissingPhysicalRow;
                else if (item.Count > 1) issue = ReadbackIssue.DuplicatePhysicalRow;
                else
                {
                    var row = item.First;
                    issue = row.Container != physicalContainer || row.Slot != row.ReadIndex || row.ReadIndex is < 0 or >= 1000
                        ? ReadbackIssue.InvalidLayout : row.Quantity < 0 ? ReadbackIssue.InvalidQuantity : row.Flags != 0 ? ReadbackIssue.InvalidFlags
                        : row.NamedAmount is null ? ReadbackIssue.GetterUnavailable : row.Quantity != row.NamedAmount.Value ? ReadbackIssue.GetterMismatch
                        : contract.Getter == CurrencyGetter.Tomestones && row.ExpectedSlot != row.Slot ? ReadbackIssue.SheetSlotMismatch : ReadbackIssue.Accepted;
                    if (issue == ReadbackIssue.Accepted) values.Add(new(new(AssetNamespace.Item, row.ItemId), row.Quantity));
                }
            }
            statuses.Add(new(contract.ItemId, issue));
        }
        return new(rows.IsDefault ? default : values.ToImmutable(), statuses.ToImmutable());
    }
}
