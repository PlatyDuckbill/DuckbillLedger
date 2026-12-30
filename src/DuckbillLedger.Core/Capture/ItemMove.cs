using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public enum OwnStore { Retainer, Saddlebag }

/// <summary>An item given to the open retainer or put in the chocobo saddlebag, or taken back: what the character lost is exactly what that store got,
/// or the other way round. It is a move of the character's own item, and nothing is concluded from a change of only one side.</summary>
public sealed record ItemMove(ObservationId Id, Guid Receipt, OwnStore Store, ulong Owner, AssetKey Asset, string Quantity, long StoreBefore, long StoreAfter,
    DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    public const string Contract = "item-move/v1", Version = "quantity-item-move/v1";
    public const long MaximumStored = 100_000_000;
    AssetKey IReadEvidence.Explains => Asset;
    string IReadEvidence.Classification => Version;

    public static FlowCause CauseOf(OwnStore store) => store == OwnStore.Retainer ? FlowCause.RetainerItem : FlowCause.SaddlebagItem;

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && Enum.IsDefined(Store) && Owner != 0 && MonotonicTicks >= 0 &&
        Asset is { Namespace: AssetNamespace.Item, Id: > 1 } && Quantity is { Length: > 0 and <= 160 } &&
        StoreBefore is >= 0 and <= MaximumStored && StoreAfter is >= 0 and <= MaximumStored && StoreBefore != StoreAfter;

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity &&
        (Store != OwnStore.Saddlebag || Owner == quantity.Character.ContentId) && MarketListing.Change(quantity, Asset) == StoreBefore - StoreAfter;

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The item change is not this move.", nameof(quantity));
        const string evidence = "own item and the open store changed by the same count in opposite directions; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [.. MarketListing.Values(quantity, Asset).OrderBy(row => row.Domain.ToString(), StringComparer.Ordinal).Select((row, i) => new FlowLeg(row.Domain, Asset, row.Value.Name, row.Value.IsCurrency, FlowKind.Transfer,
                Math.Abs(row.Value.After - row.Value.Before!.Value), Confidence.Estimated, true, evidence, row.Value.After < row.Value.Before, Receipt, i, CauseOf(Store), quantity.Id.ToString(), Id.ToString()))]);
    }
}

/// <summary>What a store held in one read. Parts tells which of its bags were loaded, because a bag that loads later is not an item that arrived.</summary>
public sealed record StoreContents(int Parts, IReadOnlyDictionary<AssetKey, long> Items);

/// <summary>Compares the contents of one open store with the character's own records of the same second. Many items can move at once, each with its own count.</summary>
public sealed class ItemMoveTracker(OwnStore store, long ticksPerSecond)
{
    /// <summary>More than this in one record is not split up. The matcher has a limit as well, and an incomplete explanation is worse than none.</summary>
    public const int MaximumItems = 64;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<(AssetKey Asset, long Before, long After, long Ticks)> changes = [];
    private readonly List<(CaptureEnvelope Quantity, HashSet<AssetKey> Told)> open = [];
    private StoreContents? contents;
    private ulong owner;

    public int Changes { get; private set; }
    public int Found { get; private set; }

    public void Reset() { owner = 0; contents = null; changes.Clear(); open.Clear(); }

    /// <param name="now">Null while the store is not loaded.</param>
    /// <returns>True when the store changed, so that the character's own places are read again soon.</returns>
    public bool Observe(ulong current, StoreContents? now, long ticks)
    {
        if (current == 0) { Reset(); return false; }
        if (current != owner) { Reset(); owner = current; }
        var before = contents; contents = now;
        if (now is null || before is null || before.Parts != now.Parts) { changes.Clear(); return false; }
        var changed = before.Items.Keys.Union(now.Items.Keys).Where(asset => before.Items.GetValueOrDefault(asset) != now.Items.GetValueOrDefault(asset)).ToArray();
        foreach (var asset in changed) { changes.Add((asset, before.Items.GetValueOrDefault(asset), now.Items.GetValueOrDefault(asset), ticks)); Changes++; }
        if (changes.Count > 512) changes.RemoveRange(0, changes.Count - 512);
        return changed.Length > 0;
    }

    public void Changed(CaptureEnvelope quantity) { if (owner != 0 && ReadEvidence.Changed(quantity) && open.Count < 16) open.Add((quantity, [])); }

    /// <param name="next">Gives the number of the next saved original.</param>
    public ImmutableArray<ItemMove> Take(long ticks, Func<ObservationId> next)
    {
        if (open.Count == 0 && changes.Count == 0) return [];
        var result = ImmutableArray.CreateBuilder<ItemMove>();
        foreach (var (quantity, told) in open.ToArray())
        {
            var assets = quantity.Updates.SelectMany(update => update.Values).Where(value => value.Before != value.After).Select(value => value.Asset).Distinct().Where(asset => !told.Contains(asset)).ToArray();
            if (assets.Length + told.Count <= MaximumItems) foreach (var asset in assets)
            {
                if (MarketListing.Change(quantity, asset) is not { } change || change == 0) continue;
                if (Find(asset, change, quantity.MonotonicTicks) is not { } found) continue;
                var move = new ItemMove(next(), Guid.NewGuid(), store, owner, asset, quantity.Id.ToString(), changes[found[0]].Before, changes[found[^1]].After, quantity.ObservedAt, quantity.MonotonicTicks);
                foreach (var at in found.Reverse()) changes.RemoveAt(at);
                if (!move.Matches(quantity)) continue;
                told.Add(asset); result.Add(move); Found++;
            }
            if (ticks - quantity.MonotonicTicks > frequency * 5 / 4) open.RemoveAll(row => row.Quantity == quantity);
        }
        changes.RemoveAll(row => ticks - row.Ticks > 3 * frequency);
        return result.ToImmutable();
    }

    // The character's places are read less often than an item can be moved, so one record can stand for several changes of the store that follow each other.
    private int[]? Find(AssetKey asset, long change, long at)
    {
        var near = Enumerable.Range(0, changes.Count).Where(i => changes[i].Asset == asset && Math.Abs(changes[i].Ticks - at) <= 3 * frequency / 2).ToArray();
        for (var first = 0; first < near.Length; first++)
        {
            long sum = 0;
            for (var last = first; last < near.Length; last++)
            {
                var row = changes[near[last]]; var part = row.Before - row.After;
                if (Math.Sign(part) != Math.Sign(change) || last > first && changes[near[last - 1]].After != row.Before) break;
                if ((sum += part) == change) return near[first..(last + 1)];
                if (Math.Abs(sum) > Math.Abs(change)) break;
            }
        }
        return null;
    }
}
