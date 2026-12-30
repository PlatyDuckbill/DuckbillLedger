using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>An item put on the market or taken back: what the character lost is exactly what the open retainer's market list got, or the other way round.
/// It is a move of the character's own item. A listing that disappears without this is nothing, and never a sale.</summary>
public sealed record MarketListing(ObservationId Id, Guid Receipt, ulong Retainer, AssetKey Asset, string Quantity, long ListedBefore, long ListedAfter,
    DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    public const string Contract = "market-listing/v1", Version = "quantity-market-listing/v1";
    public const long MaximumListed = 100_000_000;
    AssetKey IReadEvidence.Explains => Asset;
    string IReadEvidence.Classification => Version;

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && Retainer != 0 && MonotonicTicks >= 0 &&
        Asset is { Namespace: AssetNamespace.Item, Id: > 1 } && Quantity is { Length: > 0 and <= 160 } &&
        ListedBefore is >= 0 and <= MaximumListed && ListedAfter is >= 0 and <= MaximumListed && ListedBefore != ListedAfter;

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity && Change(quantity, Asset) == ListedBefore - ListedAfter;

    /// <summary>What the character's own places gained or lost together. Null: unclear, or more than one direction.</summary>
    internal static long? Change(CaptureEnvelope quantity, AssetKey asset)
    {
        if (quantity.Id.Source is not (CharacterInventoryProjector.Source or CharacterArmouryProjector.Source) || !ReadEvidence.Changed(quantity)) return null;
        long total = 0;
        foreach (var (domain, value) in Values(quantity, asset))
        {
            if (value.Before is not { } before || !CauseLogContracts.AllowsQuantity(asset, domain, quantity.Character, quantity.Id.Source, FlowCause.MarketListing)) return null;
            var change = value.After - before; if (total != 0 && change != 0 && Math.Sign(change) != Math.Sign(total)) return null;
            total += change;
        }
        return total;
    }

    internal static IEnumerable<(LedgerDomain Domain, BalanceValue Value)> Values(CaptureEnvelope quantity, AssetKey asset) =>
        quantity.Updates.SelectMany(update => update.Values.Where(value => value.Asset == asset && value.Before != value.After).Select(value => (update.Domain, value)));

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The item change is not this listing.", nameof(quantity));
        const string evidence = "own item and the open retainer's market list changed by the same count; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [.. Values(quantity, Asset).OrderBy(row => row.Domain.ToString(), StringComparer.Ordinal).Select((row, i) => new FlowLeg(row.Domain, Asset, row.Value.Name, row.Value.IsCurrency, FlowKind.Transfer,
                Math.Abs(row.Value.After - row.Value.Before!.Value), Confidence.Estimated, true, evidence, row.Value.After < row.Value.Before, Receipt, i, FlowCause.MarketListing, quantity.Id.ToString(), Id.ToString()))]);
    }
}

public readonly record struct MarketListingChange(CaptureEnvelope Quantity, ulong Retainer, AssetKey Asset, long Before, long After)
{
    public MarketListing Saved(ObservationId id) => new(id, Guid.NewGuid(), Retainer, Asset, Quantity.Id.ToString(), Before, After, Quantity.ObservedAt, Quantity.MonotonicTicks);
}

/// <summary>Follows the market list of the retainer that is proven to be open. One item that changes there is compared with the character's own records of the same second.</summary>
public sealed class MarketListingTracker(long ticksPerSecond)
{
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<(AssetKey Asset, long Before, long After, long Ticks)> changes = [];
    private readonly List<CaptureEnvelope> open = [];
    private IReadOnlyDictionary<AssetKey, long>? listed;
    private ulong owner;

    public int Changes { get; private set; }
    public int Found { get; private set; }

    public void Reset() { owner = 0; listed = null; changes.Clear(); open.Clear(); }

    /// <param name="now">Counts by item, or null while the list is not loaded.</param>
    /// <returns>True when the list changed, so that the character's own places are read soon.</returns>
    public bool Observe(ulong current, IReadOnlyDictionary<AssetKey, long>? now, long ticks)
    {
        if (current == 0) { Reset(); return false; }
        if (current != owner) { Reset(); owner = current; }
        var before = listed; listed = now;
        if (now is null || before is null) { changes.Clear(); return false; }
        var changed = before.Keys.Union(now.Keys).Where(asset => before.GetValueOrDefault(asset) != now.GetValueOrDefault(asset)).Take(2).ToArray();
        if (changed.Length == 0) return false;
        // Several items at once are a list that was loaded, not one listing.
        if (changed.Length > 1) { changes.Clear(); return false; }
        changes.Add((changed[0], before.GetValueOrDefault(changed[0]), now.GetValueOrDefault(changed[0]), ticks)); Changes++; if (changes.Count > 32) changes.RemoveAt(0);
        return true;
    }

    public void Changed(CaptureEnvelope quantity) { if (owner != 0 && ReadEvidence.Changed(quantity) && open.Count < 16) open.Add(quantity); }

    public ImmutableArray<MarketListingChange> Take(long ticks)
    {
        if (open.Count == 0 && changes.Count == 0) return [];
        var result = ImmutableArray.CreateBuilder<MarketListingChange>();
        foreach (var quantity in open.ToArray())
        {
            foreach (var asset in quantity.Updates.SelectMany(update => update.Values).Select(value => value.Asset).Distinct())
            {
                if (MarketListing.Change(quantity, asset) is not { } change || change == 0) continue;
                var at = changes.FindIndex(row => row.Asset == asset && row.Before - row.After == change && Math.Abs(row.Ticks - quantity.MonotonicTicks) <= 3 * frequency / 2);
                if (at < 0) continue;
                result.Add(new(quantity, owner, asset, changes[at].Before, changes[at].After)); changes.RemoveAt(at); Found++;
            }
            if (ticks - quantity.MonotonicTicks > frequency) open.Remove(quantity);
        }
        changes.RemoveAll(row => ticks - row.Ticks > 3 * frequency);
        return result.ToImmutable();
    }
}
