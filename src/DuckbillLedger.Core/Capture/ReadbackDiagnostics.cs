using System.Collections.Immutable;
using DuckbillLedger.Core.Inventory;

namespace DuckbillLedger.Core.Capture;

public enum ReadbackIssue
{
    NotRead, Accepted, ContractUnavailable, AddressUnavailable, ContainerMissing, ContainerTypeMismatch,
    NotLoaded, InvalidBounds, MissingPhysicalRow, DuplicatePhysicalRow, SymbolicRow, InvalidLayout,
    InvalidFlags, InvalidQuantity, GetterUnavailable, GetterMismatch, SheetSlotMismatch, ItemNamespaceMismatch,
}
public readonly record struct CurrencyReadStatus(uint ItemId, ReadbackIssue Issue);
public sealed record CurrencyReadReport(ImmutableArray<InventoryValue> Values, ImmutableArray<CurrencyReadStatus> Wallets);
public sealed record ReadbackDiagnostics(ReadbackIssue KeyItems, ImmutableArray<CurrencyReadStatus> Wallets);

public static class KeyItemReadbackAdmission
{
    public static ReadbackIssue Physical(bool symbolic, int container, int expectedContainer, int slot, int readIndex, long quantity, byte flags, uint itemId)
    {
        if (symbolic) return ReadbackIssue.SymbolicRow;
        if (container != expectedContainer || slot != readIndex || readIndex is < 0 or >= CharacterKeyItemsProjector.MaximumSlots) return ReadbackIssue.InvalidLayout;
        if (quantity < 0 || itemId == 0 && quantity != 0 || itemId != 0 && quantity == 0) return ReadbackIssue.InvalidQuantity;
        if (flags != 0) return ReadbackIssue.InvalidFlags;
        return ReadbackIssue.Accepted;
    }
    public static ReadbackIssue Identity(bool isEventItem, uint baseId) => isEventItem && baseId != 0
        ? ReadbackIssue.Accepted : ReadbackIssue.ItemNamespaceMismatch;
}
