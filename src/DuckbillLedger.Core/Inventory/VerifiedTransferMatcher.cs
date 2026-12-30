namespace DuckbillLedger.Core.Inventory;

public readonly record struct TransferReceipt(Guid Id, Guid Session, InventoryDomain From, InventoryDomain To,
    AssetKey Asset, long Quantity, long FromSequence, long ToSequence);
public readonly record struct VerifiedTransfer(Guid ReceiptId, InventoryDelta From, InventoryDelta To, long Quantity);

/// <summary>
/// Pure validation, not a ledger write. A validated adapter must bind both changes in a receipt;
/// matching amounts alone are not proof. Persistent application must deduplicate by receipt/session.
/// </summary>
public static class VerifiedTransferMatcher
{
    public static VerifiedTransfer? Match(TransferReceipt receipt, InventoryDelta from, InventoryDelta to)
    {
        if (receipt.Id == Guid.Empty || receipt.Session == Guid.Empty || receipt.Quantity <= 0 || !receipt.Asset.IsValid ||
            !from.Domain.Owner.IsValid || !to.Domain.Owner.IsValid || from.Domain.Container < 0 || to.Domain.Container < 0 ||
            from.Context.Generation < 0 || to.Context.Generation < 0 || from.Slot < 0 || to.Slot < 0 ||
            from.Sequence <= 0 || to.Sequence <= 0 ||
            receipt.From == receipt.To || from.Context.Session != receipt.Session || to.Context.Session != receipt.Session ||
            from.Domain != receipt.From || to.Domain != receipt.To ||
            from.Context.Owner != from.Domain.Owner || to.Context.Owner != to.Domain.Owner ||
            from.Sequence != receipt.FromSequence || to.Sequence != receipt.ToSequence ||
            from.Evidence != SnapshotEvidence.VerifiedReceipt || to.Evidence != SnapshotEvidence.VerifiedReceipt ||
            !from.Before.IsValid || !from.After.IsValid || !to.Before.IsValid || !to.After.IsValid) return null;
        // A receipt cannot turn an asset replacement into a same-asset transfer.
        if (!Compatible(from.Before, receipt.Asset) || !Compatible(from.After, receipt.Asset) ||
            !Compatible(to.Before, receipt.Asset) || !Compatible(to.After, receipt.Asset)) return null;
        var removed = from.Before.Quantity - from.After.Quantity;
        var added = to.After.Quantity - to.Before.Quantity;
        return removed == receipt.Quantity && added == receipt.Quantity ? new(receipt.Id, from, to, receipt.Quantity) : null;
    }

    private static bool Compatible(InventoryValue value, AssetKey asset) => value.IsEmpty || value.Asset == asset;
}
