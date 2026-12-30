namespace DuckbillLedger.Core.Inventory;

public enum InventoryOwnerKind { Character, Retainer }
public readonly record struct InventoryOwner(InventoryOwnerKind Kind, ulong Id)
{
    public bool IsValid => Enum.IsDefined(Kind) && Id != 0;
}

public readonly record struct InventoryDomain(InventoryOwner Owner, int Container);
public readonly record struct InventoryContext(Guid Session, long Generation, InventoryOwner Owner);
public enum SnapshotEvidence { Unverified, CurrentCharacterView, VerifiedReceipt }
public enum InventoryAdmission
{
    AwaitingSnapshot, ObservedChange, NoChange, BeforeMismatch,
    StaleContext, StaleSequence, Invalid, CapacityExceeded,
}
public enum DomainAvailability { AwaitingSnapshot, Observed, Verified, NeedsReconciliation }

/// <summary>Zero quantity with a valid asset is a known zero wallet. Default is an empty slot.</summary>
public readonly record struct InventoryValue(AssetKey Asset, long Quantity)
{
    public bool IsEmpty => Asset == default && Quantity == 0;
    public bool IsValid => IsEmpty || Asset.IsValid && Quantity >= 0;
}

public readonly record struct InventoryDelta(
    InventoryContext Context, InventoryDomain Domain, int Slot, long Sequence,
    InventoryValue Before, InventoryValue After, SnapshotEvidence Evidence);

public readonly record struct InventoryDecision(InventoryAdmission Admission, InventoryDelta? Delta = null)
{
    public bool HasChange => Admission == InventoryAdmission.ObservedChange && Delta is not null;
}

public sealed record InventoryDomainView(InventoryDomain Domain, DomainAvailability Availability,
    InventoryValue[] LastBaseline, IReadOnlyDictionary<int, InventoryValue> PendingAfter);

public readonly record struct InventoryGuardSummary(int Domains, int PendingDomains, int VerifiedDomains,
    long SuppressedChanges, long BeforeMismatches, long ObservedChanges);
