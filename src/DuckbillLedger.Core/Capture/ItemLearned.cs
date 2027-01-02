using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>An item that teaches something, such as a mount, a card or a portrait book, was used: one of it left, and what it teaches changed from unknown to known.
/// The game has no common message for this.</summary>
public sealed record ItemLearned(ObservationId Id, Guid Receipt, AssetKey Asset, string Quantity, DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    public const string Contract = "item-learned/v1", Version = "quantity-item-learned/v1";
    /// <summary>Not saved for an item that taught something, so those records stay as they were.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public UsedBy By { get; init; }
    AssetKey IReadEvidence.Explains => Asset;
    string IReadEvidence.Classification => Version;

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && MonotonicTicks >= 0 && Enum.IsDefined(By) &&
        Asset is { IsValid: true, Namespace: AssetNamespace.Item, Id: > 19, IsCollectable: false } && Quantity is { Length: > 0 and <= 160 };

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity &&
        quantity.Id.Source == CharacterInventoryProjector.Source && MarketListing.Change(quantity, Asset) == -1 && MarketListing.Values(quantity, Asset).Count() == 1;

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The change is not the use of this item.", nameof(quantity));
        var evidence = $"one item left and {By switch { UsedBy.Effect => "the effect of exactly this food or medicine began or became longer", UsedBy.Cast => "the character had just cast it", UsedBy.Recast => "the timer until its next use had just begun", _ => "what it teaches changed from unknown to known" }}; estimated, not a server transaction receipt";
        var (domain, value) = MarketListing.Values(quantity, Asset).Single();
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [new FlowLeg(domain, Asset, value.Name, value.IsCurrency, CauseLogContracts.Kind(FlowCause.ItemUse, true), 1, Confidence.Estimated, true, evidence, true, Receipt, 0, FlowCause.ItemUse, quantity.Id.ToString(), Id.ToString())]);
    }
}

/// <summary>Remembers for the carried items that teach something whether it was still unknown, and looks again after one of them left.</summary>
public sealed class ItemLearnedTracker(long ticksPerSecond)
{
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly HashSet<uint> unknown = [];
    private readonly List<(CaptureEnvelope Quantity, AssetKey Asset)> left = [];
    private readonly List<(AssetKey Asset, long Ticks)> told = [];

    public int Found { get; private set; }
    public bool Waiting => left.Count > 0;
    public void Reset() { unknown.Clear(); left.Clear(); told.Clear(); }
    /// <summary>A message of the game that explains this item is better.</summary>
    public void Told(AssetKey asset, long ticks) { if (told.Count >= 256) told.RemoveAt(0); told.Add((asset, ticks)); }

    /// <summary>The state while the item is carried. Call it after the changes of the same read, because an item that just left is judged by the state before.</summary>
    public void Carried(uint item, bool known) { if (known) unknown.Remove(item); else if (unknown.Count < 1024) unknown.Add(item); }

    public void Changed(CaptureEnvelope quantity)
    {
        if (quantity.Id.Source != CharacterInventoryProjector.Source || !ReadEvidence.Changed(quantity) || left.Count >= 32) return;
        foreach (var asset in quantity.Updates.SelectMany(update => update.Values).Where(value => value.Before != value.After && unknown.Contains(value.Asset.Id)).Select(value => value.Asset).Distinct())
            if (MarketListing.Change(quantity, asset) == -1) left.Add((quantity, asset));
    }

    /// <param name="known">Whether what the item teaches is known now.</param>
    public ImmutableArray<ItemLearned> Take(long ticks, Func<uint, bool> known, Func<ObservationId> next)
    {
        if (left.Count == 0) { told.RemoveAll(row => ticks - row.Ticks > 5 * frequency); return []; }
        var result = ImmutableArray.CreateBuilder<ItemLearned>();
        foreach (var group in left.ToArray().GroupBy(row => row.Asset.Id))
        {
            if (!known(group.Key)) continue;
            left.RemoveAll(row => row.Asset.Id == group.Key); unknown.Remove(group.Key);
            // Two of them left. Only one was used, and which one is not known.
            if (group.ToArray() is not [var (quantity, asset)] || told.Any(row => row.Asset == asset && Math.Abs(row.Ticks - quantity.MonotonicTicks) <= frequency * 5 / 4)) continue;
            var learned = new ItemLearned(next(), Guid.NewGuid(), asset, quantity.Id.ToString(), quantity.ObservedAt, quantity.MonotonicTicks);
            if (learned.Matches(quantity)) { result.Add(learned); Found++; }
        }
        left.RemoveAll(row => ticks - row.Quantity.MonotonicTicks > 3 * frequency - frequency / 4);
        return result.ToImmutable();
    }
}
