namespace DuckbillLedger.Core.Inventory;

/// <summary>
/// Caller owns synchronization. SDK Before is never a baseline for a new owner/context.
/// Receipt proof must come from a separate validated adapter, not Ready/IsLoaded or a timeout.
/// </summary>
public sealed class OwnedInventoryState
{
    private const int MaximumDomains = 128;
    private const int MaximumSlots = 1000;
    private readonly Dictionary<InventoryDomain, DomainState> domains = [];
    private Guid session;
    private InventoryOwner character;
    private InventoryOwner selected;
    private long generation;
    private long suppressed, mismatches, observed;

    public void BeginSession(Guid id, CharacterKey key)
    {
        if (id == Guid.Empty || !key.IsValid) throw new ArgumentException("A valid character session is required.");
        Clear();
        session = id;
        character = new(InventoryOwnerKind.Character, key.ContentId);
    }

    public void Clear()
    {
        domains.Clear();
        session = Guid.Empty;
        character = selected = default;
        generation = suppressed = mismatches = observed = 0;
    }

    public void SelectRetainer(ulong id)
    {
        if (session == Guid.Empty) return;
        var next = id == 0 ? default : new InventoryOwner(InventoryOwnerKind.Retainer, id);
        if (selected == next) return;
        // Preserve each owner's last baseline, but invalidate continuity on every leave/re-enter.
        foreach (var state in domains.Values)
            if (state.Domain.Owner.Kind == InventoryOwnerKind.Retainer)
            {
                state.Availability = DomainAvailability.AwaitingSnapshot;
                state.Pending.Clear();
            }
        selected = next;
        generation++;
    }

    public InventoryContext CharacterContext => session == Guid.Empty ? default : new(session, 0, character);
    public InventoryContext RetainerContext => session == Guid.Empty || !selected.IsValid
        ? default : new(session, generation, selected);

    /// <summary>A skipped callback invalidates continuity; it must never be bridged by later SDK Before.</summary>
    public void InvalidateContinuity()
    {
        foreach (var state in domains.Values)
        {
            state.Availability = DomainAvailability.NeedsReconciliation;
            state.Pending.Clear();
        }
    }

    /// <summary>Unverified snapshots cannot promote a domain. Full slot coverage is mandatory.</summary>
    public bool TrySetBaseline(InventoryContext context, int container, long sequence,
        IReadOnlyList<InventoryValue> slots, SnapshotEvidence evidence, Guid receipt = default)
    {
        ArgumentNullException.ThrowIfNull(slots);
        if (!IsCurrent(context) || container < 0 || sequence <= 0 || slots.Count is < 1 or > MaximumSlots ||
            !Enum.IsDefined(evidence) || evidence == SnapshotEvidence.Unverified ||
            evidence == SnapshotEvidence.CurrentCharacterView && context.Owner.Kind != InventoryOwnerKind.Character ||
            evidence == SnapshotEvidence.VerifiedReceipt && receipt == Guid.Empty) return false;
        var domain = new InventoryDomain(context.Owner, container);
        if (domains.TryGetValue(domain, out var previous) &&
            previous.Context == context && sequence <= previous.LastSequence) return false;
        // Validate and copy before changing an existing baseline.
        var copy = new InventoryValue[slots.Count];
        for (var i = 0; i < copy.Length; i++)
        {
            if (!slots[i].IsValid) return false;
            copy[i] = slots[i];
        }
        if (!domains.ContainsKey(domain) && domains.Count >= MaximumDomains) return false;
        domains[domain] = new(domain, context, copy, sequence, evidence);
        return true;
    }

    public InventoryDecision Observe(InventoryContext context, int container, int slot, long sequence,
        InventoryValue sdkBefore, InventoryValue after)
    {
        if (!IsCurrent(context)) return new(InventoryAdmission.StaleContext);
        if (container < 0 || slot is < 0 or >= MaximumSlots || sequence <= 0 || !sdkBefore.IsValid || !after.IsValid)
        {
            if (domains.TryGetValue(new(context.Owner, container), out var damaged))
            {
                damaged.Availability = DomainAvailability.NeedsReconciliation;
                damaged.Pending.Clear();
            }
            return new(InventoryAdmission.Invalid);
        }
        var domain = new InventoryDomain(context.Owner, container);
        if (!domains.TryGetValue(domain, out var state))
        {
            if (domains.Count >= MaximumDomains) return new(InventoryAdmission.CapacityExceeded);
            state = new(domain, context, [], 0, SnapshotEvidence.Unverified);
            domains.Add(domain, state);
        }
        if (state.Context != context)
        {
            state.Context = context;
            state.LastSequence = 0;
            state.Availability = DomainAvailability.AwaitingSnapshot;
            state.Pending.Clear();
        }
        if (sequence <= state.LastSequence) return new(InventoryAdmission.StaleSequence);
        state.LastSequence = sequence;
        if (state.Availability is DomainAvailability.AwaitingSnapshot or DomainAvailability.NeedsReconciliation)
        {
            state.Pending[slot] = after;
            suppressed++;
            return new(InventoryAdmission.AwaitingSnapshot);
        }
        if (slot >= state.Baseline.Length || state.Baseline[slot] != sdkBefore)
        {
            // A missed update or foreign cache cannot be silently adopted as a transaction.
            state.Availability = DomainAvailability.NeedsReconciliation;
            state.Pending[slot] = after;
            suppressed++;
            mismatches++;
            return new(InventoryAdmission.BeforeMismatch);
        }
        var ownBefore = state.Baseline[slot];
        state.Baseline[slot] = after;
        if (ownBefore == after) return new(InventoryAdmission.NoChange);
        observed++;
        return new(InventoryAdmission.ObservedChange,
            new(context, domain, slot, sequence, ownBefore, after, state.Evidence));
    }

    public InventoryDomainView? View(InventoryDomain domain)
    {
        if (!domains.TryGetValue(domain, out var state)) return null;
        return new(domain, state.Availability, (InventoryValue[])state.Baseline.Clone(),
            new System.Collections.ObjectModel.ReadOnlyDictionary<int, InventoryValue>(new Dictionary<int, InventoryValue>(state.Pending)));
    }

    public InventoryGuardSummary Summary() => new(domains.Count,
        domains.Values.Count(d => d.Availability is DomainAvailability.AwaitingSnapshot or DomainAvailability.NeedsReconciliation),
        domains.Values.Count(d => d.Availability == DomainAvailability.Verified), suppressed, mismatches, observed);

    private bool IsCurrent(InventoryContext context) => session != Guid.Empty && context.Session == session &&
        context.Owner.IsValid && (context.Owner.Kind == InventoryOwnerKind.Character
            ? context.Owner == character && context.Generation == 0
            : context.Owner == selected && context.Generation == generation);

    private sealed class DomainState(InventoryDomain domain, InventoryContext context,
        InventoryValue[] baseline, long sequence, SnapshotEvidence evidence)
    {
        public InventoryDomain Domain { get; } = domain;
        public InventoryContext Context = context;
        public InventoryValue[] Baseline { get; } = baseline;
        public Dictionary<int, InventoryValue> Pending { get; } = [];
        public long LastSequence = sequence;
        public SnapshotEvidence Evidence { get; } = evidence;
        public DomainAvailability Availability = evidence switch
        {
            SnapshotEvidence.VerifiedReceipt => DomainAvailability.Verified,
            SnapshotEvidence.CurrentCharacterView => DomainAvailability.Observed,
            _ => DomainAvailability.AwaitingSnapshot,
        };
    }
}
