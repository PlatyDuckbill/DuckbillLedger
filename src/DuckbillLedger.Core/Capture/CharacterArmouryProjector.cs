using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public sealed record ArmouryProjection(ImmutableArray<CaptureEnvelope> Observations, ImmutableArray<LedgerDomain> Gaps);

/// <summary>Physical personal armoury quantities only; no gearset/symbolic copies, item attributes
/// or invented causes. One bounded, atomic observation per container preserves the ledger's cap.</summary>
public sealed class CharacterArmouryProjector
{
    public const string Source = "character-armoury-view/v1";
    public const int MaximumSlots = 50;
    // Persisted InventoryType IDs. The plugin reads the matching named SDK constants, never offsets.
    // Removed waist storage, retainer equipment and gearset reference slots are deliberately absent.
    public static ImmutableArray<int> Containers { get; } = [3200, 3201, 3202, 3203, 3205, 3206, 3207, 3208, 3209, 3300, 3400, 3500];
    private sealed class State { public long Epoch = 1; public Dictionary<AssetKey, long>? Values; }
    private readonly Dictionary<int, State> states = Containers.ToDictionary(c => c, _ => new State());
    private LedgerSession session;
    private long sequence;
    public int ObservedContainers => states.Values.Count(s => s.Values is not null);

    public void Begin(LedgerSession value)
    {
        if (!value.IsValid) throw new ArgumentException("Valid character session required.");
        session = value; sequence = 0;
        foreach (var state in states.Values) { state.Values = null; state.Epoch = 1; }
    }

    public ImmutableArray<LedgerDomain> Invalidate()
    {
        var gaps = ImmutableArray.CreateBuilder<LedgerDomain>();
        foreach (var (type, state) in states)
        {
            if (state.Values is not null) gaps.Add(Domain(type));
            state.Values = null; state.Epoch++;
        }
        return gaps.ToImmutable();
    }

    public ArmouryProjection Project(ImmutableArray<CharacterBag> views, DateTimeOffset observedAt, long monotonicTicks)
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        if (monotonicTicks < 0) throw new ArgumentException("Invalid observation time.");
        var next = new Dictionary<int, Dictionary<AssetKey, long>>();
        if (!views.IsDefault)
        {
            if (views.Length > Containers.Length) throw new ArgumentException("Armoury domain capacity exceeded.");
            foreach (var view in views)
            {
                if (view is null || !states.ContainsKey(view.Container) || view.Slots.IsDefaultOrEmpty || view.Slots.Length > MaximumSlots ||
                    !next.TryAdd(view.Container, new())) throw new ArgumentException("Invalid armoury coverage.");
                var values = next[view.Container];
                foreach (var slot in view.Slots)
                {
                    if (!slot.IsValid || !slot.IsEmpty && (slot.Asset.Namespace != AssetNamespace.Item || slot.Asset.Id == 1 || slot.Quantity != 1))
                        throw new ArgumentException("Invalid physical armoury slot.");
                    if (!slot.IsEmpty) values[slot.Asset] = checked(values.GetValueOrDefault(slot.Asset) + slot.Quantity);
                }
            }
        }
        // Validation is complete before mutating any domain, so malformed copies cannot advance baselines.
        var observations = ImmutableArray.CreateBuilder<CaptureEnvelope>();
        var gaps = ImmutableArray.CreateBuilder<LedgerDomain>();
        foreach (var (type, state) in states.OrderBy(p => p.Key))
        {
            if (!next.TryGetValue(type, out var values))
            {
                if (state.Values is not null) { gaps.Add(Domain(type)); state.Values = null; state.Epoch++; }
                continue;
            }
            var previous = state.Values;
            var changed = ImmutableArray.CreateBuilder<BalanceValue>();
            foreach (var asset in values.Keys.Concat(previous is null ? Enumerable.Empty<AssetKey>() : previous.Keys).Distinct().OrderBy(LedgerKeys.Asset, StringComparer.Ordinal))
            {
                var before = previous?.GetValueOrDefault(asset) ?? 0;
                var after = values.GetValueOrDefault(asset);
                if (previous is not null && before == after) continue;
                changed.Add(new(asset, "Item " + asset.Id.ToString(CultureInfo.InvariantCulture), false, previous is null ? null : before, after));
            }
            if (previous is null || changed.Count > 0)
            {
                var observation = new CaptureEnvelope(session.Character, new(session.Id, Source, ++sequence), observedAt, monotonicTicks,
                    Source, "CurrentCharacterArmoury; physical containers only; cause unclassified; bounded net quantities; intermediate operations may be coalesced; not a server receipt",
                    [new(Domain(type), state.Epoch, previous is null, true, changed.ToImmutable())], []);
                if (!observation.IsValid) throw new InvalidOperationException("Armoury observation exceeded ledger contract.");
                observations.Add(observation);
            }
            state.Values = values;
        }
        return new(observations.ToImmutable(), gaps.ToImmutable());
    }

    private LedgerDomain Domain(int type) => new("character", session.Character.ContentId, type);
}
