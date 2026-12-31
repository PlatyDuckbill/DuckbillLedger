using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public readonly record struct TradePart(AssetKey Asset, long Count);
/// <summary>What one asset changed, and the record in which it did. The wallets, the bags and the armoury are saved apart.</summary>
public readonly record struct TradeSide(AssetKey Asset, long Change, string Record);

/// <summary>One line of a shop in the game data: what one unit costs and what it gives.</summary>
public sealed record ShopOffer(uint Shop, ImmutableArray<TradePart> Costs, ImmutableArray<TradePart> Received)
{
    public const int MaximumParts = 4;
    public bool IsValid => Shop > 0 && Costs is { IsDefaultOrEmpty: false, Length: <= MaximumParts } && Received is { IsDefaultOrEmpty: false, Length: <= MaximumParts } &&
        Costs.Concat(Received).All(part => part is { Count: > 0 and <= int.MaxValue, Asset: { IsValid: true, Namespace: AssetNamespace.Item, Id: > 1, IsCollectable: false } }) &&
        Costs.Concat(Received).Select(part => part.Asset).Distinct().Count() == Costs.Length + Received.Length;
}

/// <summary>The price tables of the shops that take something else than gil, by the first item that they give.</summary>
public static class ShopOffers
{
    /// <summary>How the game data names a cost: the item itself, or the number of a tomestone or of a special currency. Other ways are not read, so their shops stay unknown.</summary>
    public const byte ItemCost = 0, TomestoneCost = 2, SpecialCost = 3;
    public readonly record struct Cost(uint Id, uint Count, byte Type, ushort Collectability);

    /// <param name="tomestones">The item of each tomestone number that is in use now.</param>
    public static ShopOffer? Read(uint shop, IEnumerable<(uint Id, uint Count, bool Hq)> received, IEnumerable<Cost> costs, IReadOnlyDictionary<uint, uint> tomestones)
    {
        var paid = ImmutableArray.CreateBuilder<TradePart>();
        foreach (var cost in costs)
        {
            if (cost.Count == 0) continue;
            if (cost.Collectability != 0 || cost.Type is not (ItemCost or TomestoneCost or SpecialCost)) return null;
            var item = cost.Type == ItemCost ? cost.Id : cost.Type == SpecialCost ? KeptCurrencyContracts.SpecialItem(cost.Id) : tomestones.GetValueOrDefault(cost.Id);
            if (item <= 1) return null;
            paid.Add(new(new(AssetNamespace.Item, item), cost.Count));
        }
        var offer = new ShopOffer(shop, paid.ToImmutable(), [.. received.Where(part => part.Id != 0).Select(part => new TradePart(new(AssetNamespace.Item, part.Id, part.Hq), part.Count))]);
        return offer.IsValid ? offer : null;
    }

    /// <summary>The same exchange is in many shops. One of them is enough.</summary>
    public static ImmutableDictionary<AssetKey, ImmutableArray<ShopOffer>> Index(IEnumerable<ShopOffer> offers) => offers.GroupBy(offer => offer.Received[0].Asset)
        .ToImmutableDictionary(group => group.Key, group => group.DistinctBy(Same).ToImmutableArray());

    private static string Same(ShopOffer offer) => string.Join('|', offer.Costs.Select(Text).Order(StringComparer.Ordinal)) + ">" + string.Join('|', offer.Received.Select(Text).Order(StringComparer.Ordinal));
    private static string Text(TradePart part) => LedgerKeys.Asset(part.Asset) + "x" + part.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>One side of an exchange at a shop. The game does not say what was paid, but the wallet, the bags and the price table agree exactly:
/// everything the shop takes left, and everything it gives arrived, within one second.</summary>
public sealed record ShopTrade(ObservationId Id, Guid Receipt, ShopOffer Offer, long Units, ImmutableArray<TradeSide> Sides, AssetKey Asset, string Quantity,
    DateTimeOffset ObservedAt, long MonotonicTicks) : ISidedEvidence
{
    FlowCause ISidedEvidence.Cause => FlowCause.ItemExchange;
    public const string Contract = "shop-trade/v1", Version = "quantity-shop-trade/v1";
    public const long MaximumUnits = 9999;
    AssetKey IReadEvidence.Explains => Asset;
    string IReadEvidence.Classification => Version;

    /// <summary>What was paid comes first. Its record stands for the whole exchange.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Lead => Sides[0].Record;
    private static IEnumerable<(AssetKey, long)> Expected(ShopOffer offer, long units) => offer.Costs.Select(part => (part.Asset, -part.Count * units)).Concat(offer.Received.Select(part => (part.Asset, part.Count * units)));

    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && MonotonicTicks >= 0 && Offer is { IsValid: true } &&
        Units is > 0 and <= MaximumUnits && !Sides.IsDefault && Sides.All(side => side.Record is { Length: > 0 and <= 160 }) &&
        Sides.Select(side => (side.Asset, side.Change)).SequenceEqual(Expected(Offer, Units)) && Sides.Any(side => side.Asset == Asset && side.Record == Quantity);

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity && ItemNotice.Change(quantity, Asset) == Sides.First(side => side.Asset == Asset).Change;

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The change is not a side of this exchange.", nameof(quantity));
        var evidence = $"shop={Offer.Shop}; units={Units}; everything that this line of the price table takes and gives changed within a second; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [.. MarketListing.Values(quantity, Asset).OrderBy(row => row.Domain.ToString(), StringComparer.Ordinal).Select((row, i) => new FlowLeg(row.Domain, Asset, row.Value.Name, row.Value.IsCurrency, FlowKind.Conversion,
                Math.Abs(row.Value.After - row.Value.Before!.Value), Confidence.Estimated, true, evidence, row.Value.After < row.Value.Before, Receipt, i, FlowCause.ItemExchange, quantity.Id.ToString(), Id.ToString()))]);
    }
}

/// <summary>Looks for exchanges among the changes of the last seconds. A change that a message of the game already explains is left alone.</summary>
public sealed class ShopTradeTracker(long ticksPerSecond)
{
    private sealed record Part(CaptureEnvelope Quantity, AssetKey Asset, long Change) { public long Ticks => Quantity.MonotonicTicks; public bool Used { get; set; } }
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<Part> parts = [];
    private readonly List<(AssetKey Asset, bool Obtained, long Ticks)> told = [];

    public int Found { get; private set; }
    public void Reset() { parts.Clear(); told.Clear(); }

    /// <param name="obtained">The message only says that the item was received, which every exchange also does.</param>
    public void Told(AssetKey asset, bool obtained, long ticks) { if (told.Count >= 256) told.RemoveAt(0); told.Add((asset, obtained, ticks)); }

    public void Changed(CaptureEnvelope quantity)
    {
        if (!ReadEvidence.Changed(quantity) || parts.Count > 512) return;
        foreach (var asset in quantity.Updates.SelectMany(update => update.Values).Where(value => value.Before != value.After && value.Asset is { Namespace: AssetNamespace.Item, Id: > 1 }).Select(value => value.Asset).Distinct().Take(64))
            if (ItemNotice.Change(quantity, asset) is { } change and not 0) parts.Add(new(quantity, asset, change));
    }

    public ImmutableArray<ShopTrade> Take(long ticks, IReadOnlyDictionary<AssetKey, ImmutableArray<ShopOffer>> offers, Func<ObservationId> next)
    {
        if (parts.Count == 0 && told.Count == 0) return [];
        var result = ImmutableArray.CreateBuilder<ShopTrade>();
        // The other sides and the messages have a second to come.
        foreach (var came in parts.Where(part => part.Change > 0 && ticks - part.Ticks >= frequency * 5 / 4).ToArray())
        {
            if (came.Used || !offers.TryGetValue(came.Asset, out var known)) continue;
            var matches = known.Select(offer => (Offer: offer, Units: came.Change / offer.Received[0].Count, Sides: Sides(offer, came))).Where(match => match.Sides is not null).ToArray();
            // Of two lines that fit, only one that contains the whole other one is right.
            var best = matches.Where(match => matches.All(other => other.Sides!.All(side => match.Sides!.Contains(side)))).ToArray();
            if (best is not [var trade]) continue;
            foreach (var side in trade.Sides!) side.Used = true;
            if (trade.Sides.Any(side => Explained(side) is false)) continue;
            Found++; var all = trade.Sides.Select(side => new TradeSide(side.Asset, side.Change, side.Quantity.Id.ToString())).ToImmutableArray();
            foreach (var side in trade.Sides.Where(side => Explained(side) is null))
                result.Add(new(next(), Guid.NewGuid(), trade.Offer, trade.Units, all, side.Asset, side.Quantity.Id.ToString(), side.Quantity.ObservedAt, side.Ticks));
        }
        parts.RemoveAll(part => ticks - part.Ticks > 3 * frequency); told.RemoveAll(row => ticks - row.Ticks > 5 * frequency);
        return result.ToImmutable();
    }

    // Null: no message. True: a message that fits an exchange. False: something else happened, or the message tells it better.
    private bool? Explained(Part side)
    {
        var near = told.Where(row => row.Asset == side.Asset && Math.Abs(row.Ticks - side.Ticks) <= frequency * 5 / 4).ToArray();
        return near.Length == 0 ? null : side.Change > 0 && near.All(row => row.Obtained);
    }

    private Part[]? Sides(ShopOffer offer, Part came)
    {
        if (came.Change % offer.Received[0].Count != 0 || came.Change / offer.Received[0].Count is not (> 0 and <= ShopTrade.MaximumUnits and var units)) return null;
        var sides = new List<Part>();
        // In the order of the saved evidence.
        foreach (var (asset, change) in offer.Costs.Select(part => (part.Asset, -part.Count * units)).Concat(offer.Received.Select(part => (part.Asset, part.Count * units))))
        {
            var side = asset == came.Asset ? came : parts.Where(part => !part.Used && part.Asset == asset && part.Change == change && Math.Abs(part.Ticks - came.Ticks) <= frequency).OrderBy(part => Math.Abs(part.Ticks - came.Ticks)).FirstOrDefault();
            if (side is null) return null;
            sides.Add(side);
        }
        return [.. sides];
    }
}
