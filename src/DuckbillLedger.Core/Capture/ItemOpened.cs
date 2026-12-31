using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Bag: the character used the item. Appraiser: a person opened it. Map: a treasure map was deciphered.</summary>
public enum OpenedBy { Bag, Appraiser, Map }

/// <summary>One way in which the game data says that an item turns into others. Count leaves at once. Wallets and Amount: it only pays exactly that much of one of these currencies.</summary>
public sealed record Openable(OpenedBy By, long Count, ImmutableArray<uint> Wallets, long Amount = 0)
{
    public bool Pays => !Wallets.IsDefaultOrEmpty;
    public bool IsValid => By is OpenedBy.Bag or OpenedBy.Appraiser && Count is > 0 and <= ItemOpened.MaximumCount && (By != OpenedBy.Bag || Count == 1) && (Pays ? Amount > 0 : Amount == 0);
}

/// <summary>What the game data says about items that are opened. What is inside is not in it.</summary>
public static class Openables
{
    // Kinds of item use whose only effect is that the player receives something. Others teach, feed or teleport.
    private const uint Pack = 2120, Coffer = 4647, SetCoffer = 29153, Parcel = 39073, SaucerCard = 3800, SealVoucher = 41120;
    public static readonly ImmutableArray<uint> Seals = [20, 21, 22];
    public const uint SaucerPoints = 29;

    /// <param name="amount">The first number of the item use. Only the two kinds that pay a currency have it.</param>
    public static Openable? Read(uint use, uint amount) => use switch
    {
        Pack or Coffer or SetCoffer or Parcel => new(OpenedBy.Bag, 1, []),
        SaucerCard when amount > 0 => new(OpenedBy.Bag, 1, [SaucerPoints], amount),
        SealVoucher when amount > 0 => new(OpenedBy.Bag, 1, Seals, amount),
        _ => null,
    };

    /// <summary>The first numbers of a row of the appraisers: up to 32 items, and then how many of each they take.</summary>
    public static IEnumerable<(uint Item, Openable Way)> Appraiser(IReadOnlyList<uint> items, IReadOnlyList<uint> counts)
    {
        for (var i = 0; i < Math.Min(items.Count, counts.Count); i++)
            if (items[i] > 19 && new Openable(OpenedBy.Appraiser, counts[i], []) is { IsValid: true } way) yield return (items[i], way);
    }

    public static ImmutableDictionary<uint, ImmutableArray<Openable>> Index(IEnumerable<(uint Item, Openable Way)> ways) => ways.Where(row => row.Item > 19 && row.Way.IsValid)
        .GroupBy(row => row.Item).ToImmutableDictionary(group => group.Key, group => group.Select(row => row.Way).DistinctBy(way => (way.By, way.Count, way.Amount)).ToImmutableArray());
}

/// <summary>One side of an opened item: what left, or what came out of it. The game does not tell what a thing was opened for, but its own data says that this item is opened,
/// exactly as many as it takes left, and everything else arrived at that moment. A deciphered map is named by a message with both sides.</summary>
public sealed record ItemOpened(ObservationId Id, Guid Receipt, OpenedBy By, ImmutableArray<TradeSide> Sides, AssetKey Asset, string Quantity, DateTimeOffset ObservedAt, long MonotonicTicks) : ISidedEvidence
{
    FlowCause ISidedEvidence.Cause => CauseOf(By);
    public const string Contract = "item-opened/v1", Version = "quantity-item-opened/v1";
    public const int MaximumGains = 12;
    public const long MaximumCount = 999;
    public const uint DecipherMessage = 3750;
    AssetKey IReadEvidence.Explains => Asset;
    string IReadEvidence.Classification => Version;

    /// <summary>What was opened comes first. Its record stands for the whole.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Lead => Sides[0].Record;
    public static FlowCause CauseOf(OpenedBy by) => by switch { OpenedBy.Bag => FlowCause.ItemOpened, OpenedBy.Appraiser => FlowCause.ItemAppraised, _ => FlowCause.MapDeciphered };

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && MonotonicTicks >= 0 && Enum.IsDefined(By) &&
        Sides is { IsDefault: false, Length: > 1 and <= MaximumGains + 1 } && Sides.All(side => side.Asset.IsValid && side.Record is { Length: > 0 and <= 160 }) && Sides.Select(side => side.Asset).Distinct().Count() == Sides.Length &&
        Sides[0] is { Asset: { Namespace: AssetNamespace.Item, Id: > 19, IsCollectable: false }, Change: < 0 and >= -MaximumCount } && (By == OpenedBy.Appraiser || Sides[0].Change == -1) &&
        Sides.Skip(1).All(side => side.Change is > 0 and <= int.MaxValue && (By == OpenedBy.Map ? side is { Asset.Namespace: AssetNamespace.EventItem, Change: 1 } : side.Asset is { Namespace: AssetNamespace.Item, Id: > 1 })) &&
        (By != OpenedBy.Map || Sides.Length == 2) && Sides.Any(side => side.Asset == Asset && side.Record == Quantity);

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity && Change(quantity, Asset) == Sides.First(side => side.Asset == Asset).Change;

    /// <summary>The plain message that an item was used says less than this about the same item.</summary>
    public bool Absorbs(CauseLog log) => Asset == Sides[0].Asset && log.Asset == Asset && log.Quantity == -Sides[0].Change && CauseLogContracts.Cause(log.LogId) == FlowCause.ItemUse;

    /// <summary>What this record changed of one item, currency or key item. Null: unclear.</summary>
    internal static long? Change(CaptureEnvelope quantity, AssetKey asset) => asset.Namespace != AssetNamespace.EventItem ? ItemNotice.Change(quantity, asset) :
        quantity.Id.Source == CharacterKeyItemsProjector.Source && ReadEvidence.Changed(quantity) && MarketListing.Values(quantity, asset).ToArray() is [{ Value.Before: { } before } only] ? only.Value.After - before : null;

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The change is not a side of this opened item.", nameof(quantity));
        var evidence = By == OpenedBy.Map ? $"LogMessage={DecipherMessage}; the named map left and the named key item arrived; estimated, not a server transaction receipt" :
            $"opened={By}; the game data says that this item is opened, it left, and everything else arrived at that moment without another reason; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [.. MarketListing.Values(quantity, Asset).OrderBy(row => row.Domain.ToString(), StringComparer.Ordinal).Select((row, i) => new FlowLeg(row.Domain, Asset, row.Value.Name, row.Value.IsCurrency, FlowKind.Conversion,
                Math.Abs(row.Value.After - row.Value.Before!.Value), Confidence.Estimated, true, evidence, row.Value.After < row.Value.Before, Receipt, i, CauseOf(By), quantity.Id.ToString(), Id.ToString()))]);
    }
}

/// <summary>Looks for opened items among the changes of the last seconds. Two of them that could both have given the same thing explain nothing.</summary>
public sealed class ItemOpenedTracker(long ticksPerSecond)
{
    private sealed record Part(CaptureEnvelope Quantity, AssetKey Asset, long Change) { public long Ticks => Quantity.MonotonicTicks; public bool Used { get; set; } public bool Done { get; set; } }
    private enum Say { Other, Obtained, Use, Appraised }
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<Part> parts = [];
    private readonly List<(AssetKey Asset, Say Say, long Ticks)> told = [];
    private readonly List<(AssetKey Asset, long Count, long Ticks)> appraisals = [];
    private readonly List<(AssetKey Map, AssetKey Key, long Ticks)> maps = [];

    /// <summary>Items of the kinds that are opened that left, and how many of them had something beside them.</summary>
    public int Left { get; private set; }
    public int Found { get; private set; }
    public void Reset() { parts.Clear(); told.Clear(); appraisals.Clear(); maps.Clear(); }

    /// <summary>A message or another reading that explains this item.</summary>
    public void Told(AssetKey asset, FlowCause cause, long ticks) => Tell(asset, cause switch { FlowCause.ItemUse => Say.Use, FlowCause.ItemObtained or FlowCause.CurrencyObtained => Say.Obtained, _ => Say.Other }, ticks);
    /// <summary>The game said that this came out of an appraised item.</summary>
    public void Appraised(AssetKey asset, long count, long ticks) { Tell(asset, Say.Appraised, ticks); if (appraisals.Count < 32) appraisals.Add((asset, count, ticks)); }
    public void Deciphered(AssetKey map, AssetKey key, long ticks) { if (maps.Count < 16) maps.Add((map, key, ticks)); }
    private void Tell(AssetKey asset, Say say, long ticks) { if (told.Count >= 256) told.RemoveAt(0); told.Add((asset, say, ticks)); }

    public void Changed(CaptureEnvelope quantity)
    {
        if (!ReadEvidence.Changed(quantity) || parts.Count > 512) return;
        foreach (var asset in quantity.Updates.SelectMany(update => update.Values).Where(value => value.Before != value.After && value.Asset.IsValid && value.Asset != new AssetKey(AssetNamespace.Item, 1)).Select(value => value.Asset).Distinct().Take(64))
            if (ItemOpened.Change(quantity, asset) is { } change and not 0) parts.Add(new(quantity, asset, change));
    }

    public ImmutableArray<ItemOpened> Take(long ticks, IReadOnlyDictionary<uint, ImmutableArray<Openable>> known, Func<ObservationId> next)
    {
        if (parts.Count == 0 && told.Count == 0 && maps.Count == 0) return [];
        var result = ImmutableArray.CreateBuilder<ItemOpened>();
        foreach (var map in maps.Where(map => ticks - map.Ticks >= Wait).ToArray())
        {
            maps.Remove(map); var near = parts.Where(part => !part.Used && Math.Abs(part.Ticks - map.Ticks) <= frequency).ToArray();
            if (near.Where(part => part.Asset == map.Map && part.Change == -1).ToArray() is [var gone] && near.Where(part => part.Asset == map.Key && part.Change == 1).ToArray() is [var key] && !Blocked(gone)) Add(OpenedBy.Map, gone, [key]);
        }
        // What came out has a second to arrive. A person can take longer, and then only the message about it counts.
        var boxes = parts.Where(part => part.Change < 0 && !part.Used && part.Asset is { Namespace: AssetNamespace.Item, IsHq: false, IsCollectable: false } && Way(part) is not null).Select(part => (Part: part, Way: Way(part)!)).ToArray();
        foreach (var (box, way) in boxes.Where(row => !row.Part.Done && ticks - row.Part.Ticks >= Wait))
        {
            box.Done = true; Left++;
            // In a duty other things arrive all the time. Only what a person appraises is looked for there.
            if (Blocked(box) || way.By == OpenedBy.Bag && box.Quantity.Place is { Duty: > 0 }) continue;
            var near = parts.Where(part => part.Change > 0 && !part.Used && Within(box, part) && Fits(way, part)).Select(part => (Part: part, Owner: Owner(part))).ToArray();
            var gains = near.Where(row => row.Owner == box).Select(row => row.Part).ToArray();
            // The message about what was in it is exact. In a duty the plain message can be about anything.
            if (gains.Where(part => Near(part).Any(row => row.Say == Say.Appraised)).ToArray() is { Length: > 0 } named) { near = [.. near.Where(row => named.Contains(row.Part))]; gains = named; }
            else if (box.Quantity.Place is { Duty: > 0 } && gains.Any(part => Near(part).Length > 0)) continue;
            if (near.Any(row => row.Owner is null) || gains.Length is 0 or > ItemOpened.MaximumGains || gains.Select(part => part.Asset).Distinct().Count() != gains.Length || way.Pays && gains.Length != 1) continue;
            Add(way.By, box, gains);

            // The one whose record it shares, or the only one that it can belong to.
            Part? Owner(Part gain)
            {
                var could = boxes.Where(other => !other.Part.Used && !Blocked(other.Part) && Within(other.Part, gain) && Fits(other.Way, gain)).Select(other => other.Part).ToArray();
                return could.Where(other => other.Ticks == gain.Ticks).ToArray() is [var same] ? same : could is [var only] ? only : null;
            }
        }
        foreach (var word in appraisals.Where(row => ticks - row.Ticks >= Wait).ToArray())
        {
            appraisals.Remove(word);
            if (parts.Where(part => !part.Used && part.Asset == word.Asset && part.Change == word.Count && Math.Abs(part.Ticks - word.Ticks) <= frequency).ToArray() is not [var gain] ||
                boxes.Where(row => row.Way.By == OpenedBy.Appraiser && row.Part is { Used: false, Done: true } && !Blocked(row.Part) && gain.Ticks - row.Part.Ticks is var after && after >= -frequency / 4 && after <= LongestAppraisal * frequency).ToArray() is not [var (box, _)]) continue;
            Add(OpenedBy.Appraiser, box, [gain]);
        }
        parts.RemoveAll(part => ticks - part.Ticks > (LongestAppraisal + 2) * frequency); told.RemoveAll(row => ticks - row.Ticks > (LongestAppraisal + 4) * frequency);
        return result.ToImmutable();

        Openable? Way(Part part) => known.TryGetValue(part.Asset.Id, out var ways) ? ways.FirstOrDefault(way => way.Count == -part.Change) : null;
        void Add(OpenedBy by, Part gone, Part[] gains)
        {
            Part[] all = [gone, .. gains.OrderBy(part => part.Ticks).ThenBy(part => LedgerKeys.Asset(part.Asset), StringComparer.Ordinal)]; foreach (var part in all) part.Used = part.Done = true; Found++;
            var sides = all.Select(part => new TradeSide(part.Asset, part.Change, part.Quantity.Id.ToString())).ToImmutableArray();
            // A message about a received item explains it already, but never in the armoury, where such a message is not used.
            foreach (var part in all.Where(part => part == gone || Near(part) is var words && (words.Length == 0 || part.Quantity.Id.Source == CharacterArmouryProjector.Source && words.All(row => row.Say == Say.Obtained))))
                if (new ItemOpened(next(), Guid.NewGuid(), by, sides, part.Asset, part.Quantity.Id.ToString(), part.Quantity.ObservedAt, part.Ticks) is var side && side.IsValid()) result.Add(side);
        }
    }

    /// <summary>Seconds between the item that a person takes and the message about what it held.</summary>
    public const int LongestAppraisal = 8;
    // After the exchanges at shops, which know their prices, and before the matcher settles.
    private long Wait => frequency * 3 / 2;
    private (AssetKey Asset, Say Say, long Ticks)[] Near(Part part) => [.. told.Where(row => row.Asset == part.Asset && Math.Abs(row.Ticks - part.Ticks) <= frequency * 5 / 4)];
    private bool Blocked(Part box) => Near(box).Any(row => row.Say != Say.Use);
    private bool Within(Part box, Part gain) => gain.Ticks - box.Ticks is var after && after >= -frequency / 4 && after <= frequency;
    // An item that left another own place at the same time only moved.
    private bool Fits(Openable way, Part gain) => gain.Asset is { Namespace: AssetNamespace.Item, Id: > 1 } && !parts.Any(part => part.Asset == gain.Asset && part.Change < 0 && Math.Abs(part.Ticks - gain.Ticks) <= frequency) && Near(gain).All(row => row.Say is Say.Obtained || row.Say == Say.Appraised && way.By == OpenedBy.Appraiser) &&
        (way.Pays ? ItemNotice.IsWallet(gain.Asset) && way.Wallets.Contains(gain.Asset.Id) && gain.Change == way.Amount : !ItemNotice.IsWallet(gain.Asset));
}
