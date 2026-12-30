using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public sealed class CharacterEquipmentProjector
{
    private LedgerSession session;
    private sealed class State { public EquipmentObservation? Previous; public long Epoch = 1; }
    private readonly Dictionary<int, State> states = [];
    private long sequence;
    public void Begin(LedgerSession value)
    {
        if (!value.IsValid) throw new ArgumentException("Valid equipment session required.");
        session = value; sequence = 0; states.Clear();
    }
    public bool Invalidate()
        => !InvalidateDomains().IsEmpty;
    public ImmutableArray<LedgerDomain> InvalidateDomains()
    {
        var known = ImmutableArray.CreateBuilder<LedgerDomain>();
        foreach (var (container, state) in states)
        {
            if (state.Previous is not null) known.Add(new("character", session.Character.ContentId, container));
            state.Previous = null; state.Epoch++;
        }
        return known.ToImmutable();
    }
    public bool Invalidate(int container)
    {
        if (!states.TryGetValue(container, out var state)) return false;
        var known = state.Previous is not null; state.Previous = null; state.Epoch++; return known;
    }
    public CaptureEnvelope? Project(ImmutableArray<EquipmentSlotSnapshot> slots, DateTimeOffset at, long monotonic)
        => Project(EquipmentObservation.Container, slots, at, monotonic);
    public CaptureEnvelope? Project(int container, ImmutableArray<EquipmentSlotSnapshot> slots, DateTimeOffset at, long monotonic)
    {
        if (!session.IsValid || monotonic < 0) throw new InvalidOperationException("Valid equipment context required.");
        if (EquipmentObservation.MaximumSlotsFor(container) == 0) throw new ArgumentException("Unsupported equipment container.");
        if (!states.TryGetValue(container, out var state)) states.Add(container, state = new());
        var previous = state.Previous;
        // The previous available observation is already valid. Equality must include slot
        // indexing and attribute shape before bypassing allocation/validation of a new DTO.
        if (previous is { Available: true } known && SameSlots(known.Slots, slots)) return null;
        var domain = new LedgerDomain("character", session.Character.ContentId, container);
        var observed = new EquipmentObservation(domain, state.Epoch, previous is null || !previous.Available, true, slots);
        if (!observed.IsValid)
        {
            if (previous is { Available: false }) return null;
            state.Epoch++; observed = new(domain, state.Epoch, false, false, []);
        }
        state.Previous = observed;
        return new(session.Character, new(session.Id, EquipmentObservation.Source, ++sequence), at, monotonic, EquipmentObservation.Source,
            container == EquipmentObservation.Container ? "Current equipped physical slots; raw attributes only; slot comparison does not prove item continuity or action; no durability/spiritbond ticks" :
            "Current personal physical equipment slots; non-equipment occupancy is not empty; no item continuity/action or durability/spiritbond ticks",
            [], [], Equipment: observed);
    }

    private static bool SameSlots(ImmutableArray<EquipmentSlotSnapshot> old, ImmutableArray<EquipmentSlotSnapshot> next)
    {
        if (next.IsDefault || old.Length != next.Length) return false;
        if (old == next) return true;
        for (var i = 0; i < old.Length; i++)
        {
            var a = old[i]; var b = next[i];
            if (b is null || a.Slot != b.Slot || a.Asset != b.Asset || a.IsNonEquipment != b.IsNonEquipment ||
                (a.Attributes is null ? b.Attributes is not null : b.Attributes is not { IsValid: true } value || !a.Attributes.SameValues(value))) return false;
        }
        return true;
    }
}
