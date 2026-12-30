using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Complete, independently copied current-character views. Null domains mean unavailable,
/// never empty/zero. No SDK/native object may be placed in this frame.</summary>
public sealed record CharacterBag(int Container, ImmutableArray<InventoryValue> Slots);
public sealed record CharacterInventoryFrame(ImmutableArray<CharacterBag>? Bags, long? Gil,
    CharacterBag? Crystals = null, CharacterBag? Equipped = null, ImmutableArray<CharacterBag> Armoury = default,
    ImmutableArray<InventoryValue> Currencies = default, CharacterBag? KeyItems = null,
    ImmutableArray<EquipmentSlotSnapshot> EquipmentSlots = default, ImmutableArray<EquipmentContainerSnapshot> EquipmentContainers = default);
public sealed record CharacterProjection(CaptureEnvelope? Observation, ImmutableArray<LedgerDomain> Gaps);

/// <summary>Quantity observations only. Bag-local rearrangements have no quantity effect. Bag
/// deltas retain their actual domains without inventing flow origins; gil changes are UNKNOWN flows.</summary>
public sealed class CharacterInventoryProjector
{
    public const string Source = "character-current-view/v1";
    /// <summary>Marks a wallet change between the last read before an area change and the first settled read after it.</summary>
    public const string CrossingEvidence = "; net wallet change across an area change";
    private static readonly TimeSpan CrossingSettled = TimeSpan.FromSeconds(1), CrossingLimit = TimeSpan.FromSeconds(30);
    public const int MaximumBagSlots = 240;
    public const int CrystalSlots = 18;
    public const int MaximumEquippedSlots = 14;
    private readonly int currencyContainer;
    private readonly ExtraDomain crystals, equipped;
    private readonly Dictionary<int, Dictionary<AssetKey, long>> bags = [];
    private LedgerSession session;
    private long sequence, bagEpoch = 1, gilEpoch = 1;
    private long? gil, arriving, crossedSince;
    private long arrivingSince;
    private bool crossed;

    public CharacterInventoryProjector(int currencyContainer, int crystalContainer = 2001, int equippedContainer = 1000)
    {
        if (currencyContainer < 4 || crystalContainer < 4 || equippedContainer < 4 ||
            new[] { currencyContainer, crystalContainer, equippedContainer }.Distinct().Count() != 3)
            throw new ArgumentException("Independent physical containers required.", nameof(currencyContainer));
        this.currencyContainer = currencyContainer;
        crystals = new(crystalContainer, true); equipped = new(equippedContainer, false);
    }

    public bool NeedsBags => bags.Count == 0;
    public bool NeedsGil => gil is null;
    public bool NeedsCrystals => crystals.Values is null;
    public bool NeedsEquipped => equipped.Values is null;
    public LedgerSession Session => session;

    public void Begin(LedgerSession value)
    {
        if (!value.IsValid) throw new ArgumentException("Valid session required.", nameof(value));
        session = value; sequence = 0; bagEpoch = gilEpoch = 1; bags.Clear(); gil = null; crossed = false;
        crystals.Reset(); equipped.Reset();
    }

    /// <summary>With <paramref name="sameWallet"/> the same character only changes area. The bags must be read
    /// again as a whole, but gil is one number: the difference between both reads is a real change, for
    /// example the price of a teleport. Its cause stays unknown.</summary>
    public ImmutableArray<LedgerDomain> Invalidate(bool sameWallet = false)
    {
        var lost = ImmutableArray.CreateBuilder<LedgerDomain>();
        if (bags.Count > 0) foreach (var type in Enumerable.Range(0, 4)) lost.Add(Domain(type));
        crossed = sameWallet && gil is not null; arriving = crossedSince = null;
        if (!crossed) { if (gil is not null) lost.Add(Domain(currencyContainer)); gil = null; gilEpoch++; }
        foreach (var extra in new[] { crystals, equipped })
        { if (extra.Values is not null) lost.Add(Domain(extra.Container)); extra.Values = null; extra.Epoch++; }
        bags.Clear(); bagEpoch++;
        return lost.ToImmutable();
    }

    public CharacterProjection Project(CharacterInventoryFrame frame, DateTimeOffset observedAt, long monotonicTicks,
        string evidence = "CurrentCharacterView; cause unclassified; bounded current-view net quantities; intermediate operations may be coalesced; not a server receipt")
    {
        if (!session.IsValid) throw new InvalidOperationException("Begin a character session first.");
        ArgumentNullException.ThrowIfNull(frame);
        if (monotonicTicks < 0 || frame.Gil < 0) throw new ArgumentException("Invalid observation.");
        // Validate all independent copies before changing any projector state.
        var nextBags = frame.Bags is { } complete ? Aggregate(complete) : null;
        var nextCrystals = ExtraValues(frame.Crystals, crystals, CrystalSlots);
        var nextEquipped = ExtraValues(frame.Equipped, equipped, MaximumEquippedSlots);
        var updates = ImmutableArray.CreateBuilder<DomainUpdate>();
        var flows = ImmutableArray.CreateBuilder<FlowLeg>();
        var gaps = ImmutableArray.CreateBuilder<LedgerDomain>();
        if (nextBags is { } next)
        {
            var baseline = bags.Count == 0;
            foreach (var (container, values) in next.OrderBy(p => p.Key))
            {
                var balances = ImmutableArray.CreateBuilder<BalanceValue>();
                bags.TryGetValue(container, out var previous);
                foreach (var asset in values.Keys.Concat(previous is null ? Enumerable.Empty<AssetKey>() : previous.Keys).Distinct().OrderBy(LedgerKeys.Asset, StringComparer.Ordinal))
                {
                    var before = previous?.GetValueOrDefault(asset) ?? 0;
                    var after = values.GetValueOrDefault(asset);
                    if (!baseline && before == after) continue;
                    balances.Add(new(asset, Name(asset), false, baseline ? null : before, after));
                }
                if (baseline || balances.Count > 0) updates.Add(new(Domain(container), bagEpoch, baseline, true, balances.ToImmutable()));
            }
            bags.Clear(); foreach (var pair in next) bags.Add(pair.Key, pair.Value);
        }
        else if (bags.Count > 0)
        {
            foreach (var type in Enumerable.Range(0, 4)) gaps.Add(Domain(type));
            bags.Clear(); bagEpoch++;
        }

        var across = false;
        if (crossed && !Arrived(frame.Gil, monotonicTicks, out across)) { }
        else if (frame.Gil is { } amount)
        {
            if (gil != amount)
            {
                var asset = new AssetKey(AssetNamespace.Item, 1);
                updates.Add(new(Domain(currencyContainer), gilEpoch, gil is null, true, [new(asset, "Gil / 길", true, gil, amount)]));
                if (gil is { } before)
                {
                    var delta = checked(amount - before);
                    flows.Add(new(Domain(currencyContainer), asset, "Gil / 길", true, FlowKind.Unknown,
                        checked(Math.Abs(delta)), Confidence.Unclassified, true, across ? evidence + CrossingEvidence : evidence, delta < 0));
                }
            }
            gil = amount;
        }
        else if (gil is not null) { gaps.Add(Domain(currencyContainer)); gil = null; gilEpoch++; }

        ProjectExtra(crystals, nextCrystals, updates, gaps);
        ProjectExtra(equipped, nextEquipped, updates, gaps);

        var observation = updates.Count == 0 ? null : new CaptureEnvelope(session.Character,
            new(session.Id, Source, ++sequence), observedAt, monotonicTicks, Source, evidence,
            updates.ToImmutable(), flows.ToImmutable());
        if (observation is not null && !observation.IsValid) throw new InvalidOperationException("Capture exceeded its immutable observation contract.");
        return new(observation, gaps.ToImmutable());
    }

    // The first values after an area change may not be complete. A different amount has to stay the same
    // for a second. Without any value for a while, the wallet is a gap like every other place.
    private bool Arrived(long? amount, long now, out bool across)
    {
        across = false; crossedSince ??= now;
        if (amount is null)
        {
            arriving = null;
            if (Stopwatch.GetElapsedTime(crossedSince.Value, now) < CrossingLimit) return false;
        }
        else if (amount != gil)
        {
            if (amount != arriving) { arriving = amount; arrivingSince = now; return false; }
            if (Stopwatch.GetElapsedTime(arrivingSince, now) < CrossingSettled) return false;
            across = true;
        }
        crossed = false; return true;
    }

    private LedgerDomain Domain(int container) => new("character", session.Character.ContentId, container);
    private static string Name(AssetKey key) => "Item " + key.Id.ToString(CultureInfo.InvariantCulture);

    private sealed class ExtraDomain(int container, bool currency)
    {
        public int Container { get; } = container;
        public bool Currency { get; } = currency;
        public long Epoch { get; set; } = 1;
        public Dictionary<AssetKey, long>? Values { get; set; }
        public void Reset() { Values = null; Epoch = 1; }
    }

    private static Dictionary<AssetKey, long>? ExtraValues(CharacterBag? view, ExtraDomain domain, int maximum)
    {
        if (view is null) return null;
        if (view.Container != domain.Container || view.Slots.IsDefaultOrEmpty || view.Slots.Length > maximum ||
            domain.Currency && view.Slots.Length != CrystalSlots) throw new ArgumentException("Incomplete physical domain.");
        var result = new Dictionary<AssetKey, long>();
        foreach (var value in view.Slots)
        {
            if (!value.IsValid || !value.IsEmpty && (value.Asset.Namespace != AssetNamespace.Item ||
                value.Asset.Id == 1 || domain.Currency && (value.Asset.IsHq || value.Asset.IsCollectable) ||
                !domain.Currency && value.Quantity != 1)) throw new ArgumentException("Invalid physical domain quantity.");
            if (domain.Currency)
            {
                // Every crystal has a real row, including known zero; absence never invents zero.
                if (value.IsEmpty || !result.TryAdd(value.Asset, value.Quantity)) throw new ArgumentException("Crystal row missing or repeated.");
            }
            else if (!value.IsEmpty) result[value.Asset] = checked(result.GetValueOrDefault(value.Asset) + value.Quantity);
        }
        return result;
    }

    private void ProjectExtra(ExtraDomain domain, Dictionary<AssetKey, long>? next,
        ImmutableArray<DomainUpdate>.Builder updates, ImmutableArray<LedgerDomain>.Builder gaps)
    {
        var previous = domain.Values;
        if (next is null)
        {
            if (previous is not null) { gaps.Add(Domain(domain.Container)); domain.Values = null; domain.Epoch++; }
            return;
        }
        var values = ImmutableArray.CreateBuilder<BalanceValue>();
        foreach (var asset in next.Keys.Concat(previous?.Keys ?? Enumerable.Empty<AssetKey>()).Distinct().OrderBy(LedgerKeys.Asset, StringComparer.Ordinal))
        {
            var before = previous?.GetValueOrDefault(asset) ?? 0;
            var after = next.GetValueOrDefault(asset);
            if (previous is not null && before == after) continue;
            values.Add(new(asset, Name(asset), domain.Currency, previous is null ? null : before, after));
        }
        if (previous is null || values.Count > 0)
            updates.Add(new(Domain(domain.Container), domain.Epoch, previous is null, true, values.ToImmutable()));
        domain.Values = next;
    }

    private static Dictionary<int, Dictionary<AssetKey, long>> Aggregate(ImmutableArray<CharacterBag> values)
    {
        if (values.IsDefault || values.Length != 4) throw new ArgumentException("All four bags must be complete.");
        var result = new Dictionary<int, Dictionary<AssetKey, long>>(4);
        var count = 0;
        foreach (var bag in values)
        {
            if (bag is null || bag.Container is < 0 or > 3 || bag.Slots.IsDefaultOrEmpty ||
                !result.TryAdd(bag.Container, new())) throw new ArgumentException("Invalid bag coverage.");
            count += bag.Slots.Length;
            if (count > MaximumBagSlots) throw new ArgumentException("Bag capture capacity exceeded.");
            var aggregate = result[bag.Container];
            foreach (var value in bag.Slots)
            {
                if (!value.IsValid || !value.IsEmpty && (value.Asset.Namespace != AssetNamespace.Item || value.Quantity <= 0))
                    throw new ArgumentException("Invalid physical bag quantity.");
                if (value.IsEmpty) continue;
                aggregate[value.Asset] = checked(aggregate.GetValueOrDefault(value.Asset) + value.Quantity);
            }
        }
        return result;
    }

}
