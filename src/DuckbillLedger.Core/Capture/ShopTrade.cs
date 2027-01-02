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
    /// <summary>Points for gil have no line in a table, only a whole number of gil for each point. Gil is a cost nowhere else here.</summary>
    private bool IsPointExchange => Costs is [{ Count: > 0 } gil] && gil.Asset == ServicePrices.Gil && Received is [{ Count: > 0 and <= int.MaxValue } points] && points.Asset == ServicePrices.Points && gil.Count <= RetainerGilMove.MaximumGil && gil.Count % points.Count == 0;
    public bool IsValid => Shop == ShopOffers.PointCounter ? !Costs.IsDefault && !Received.IsDefault && IsPointExchange : Shop > 0 && Costs is { IsDefaultOrEmpty: false, Length: <= MaximumParts } && Received is { IsDefaultOrEmpty: false, Length: <= MaximumParts } && PartsAreValid();

    // Asked for tens of thousands of lines when the tables are read, so it makes nothing.
    private bool PartsAreValid()
    {
        var count = Costs.Length + Received.Length;
        for (var i = 0; i < count; i++)
        {
            if (Part(i) is not { Count: > 0 and <= int.MaxValue, Asset: { IsValid: true, Namespace: AssetNamespace.Item, Id: > 1, IsCollectable: false } asset }) return false;
            for (var other = 0; other < i; other++) if (Part(other).Asset == asset) return false;
        }
        return true;
    }
    private TradePart Part(int index) => index < Costs.Length ? Costs[index] : Received[index - Costs.Length];
}

/// <summary>The price tables of the shops that take something else than gil, by the first item that they give.</summary>
public static class ShopOffers
{
    /// <summary>How the game data names a cost: the item itself, or the number of a tomestone or of a special currency. Other ways are not read, so their shops stay unknown.</summary>
    public const byte ItemCost = 0, TomestoneCost = 2, SpecialCost = 3;
    /// <summary>The handler of the person who takes cards for Gold Saucer points, and what one card gives there. It is no shop, so its lines are made here.</summary>
    public const uint CardCounter = 0xB00EF, CardPoints = 29;
    /// <summary>The handler of the person who gives Gold Saucer points for gil.</summary>
    public const uint PointCounter = 0xB00F0;
    public readonly record struct Cost(uint Id, uint Count, byte Type, ushort Collectability);

    /// <param name="tomestones">The item of each tomestone number that is in use now.</param>
    public static ShopOffer? Read(uint shop, IEnumerable<(uint Id, uint Count, bool Hq)> received, IEnumerable<Cost> costs, IReadOnlyDictionary<uint, uint> tomestones) => Read(shop, [.. received], (ReadOnlySpan<Cost>)[.. costs], tomestones);

    /// <summary>The whole tables are read at the start of a recording, so a line makes only what is kept of it.</summary>
    public static ShopOffer? Read(uint shop, ReadOnlySpan<(uint Id, uint Count, bool Hq)> received, ReadOnlySpan<Cost> costs, IReadOnlyDictionary<uint, uint> tomestones)
    {
        int takes = 0, gives = 0;
        foreach (var cost in costs) if (cost.Count != 0) takes++;
        foreach (var part in received) if (part.Id != 0) gives++;
        if (takes is 0 or > ShopOffer.MaximumParts || gives is 0 or > ShopOffer.MaximumParts) return null;
        var paid = ImmutableArray.CreateBuilder<TradePart>(takes); var given = ImmutableArray.CreateBuilder<TradePart>(gives);
        foreach (var cost in costs)
        {
            if (cost.Count == 0) continue;
            if (cost.Collectability != 0 || cost.Type is not (ItemCost or TomestoneCost or SpecialCost)) return null;
            var item = cost.Type == ItemCost ? cost.Id : cost.Type == SpecialCost ? KeptCurrencyContracts.SpecialItem(cost.Id) : tomestones.GetValueOrDefault(cost.Id);
            if (item <= 1) return null;
            paid.Add(new(new(AssetNamespace.Item, item), cost.Count));
        }
        foreach (var part in received) if (part.Id != 0) given.Add(new(new(AssetNamespace.Item, part.Id, part.Hq), part.Count));
        var offer = new ShopOffer(shop, paid.MoveToImmutable(), given.MoveToImmutable());
        return offer.IsValid ? offer : null;
    }

    public static ShopOffer? Card(uint item, uint points) => new ShopOffer(CardCounter, [new(new(AssetNamespace.Item, item), 1)], [new(new(AssetNamespace.Item, CardPoints), points)]) is { IsValid: true } offer ? offer : null;

    /// <summary>The same exchange is in many shops. One of them is enough.</summary>
    public static IReadOnlyDictionary<AssetKey, ImmutableArray<ShopOffer>> Index(IEnumerable<ShopOffer> offers, IEnumerable<ShopOffer>? cards = null)
    {
        var known = new Dictionary<AssetKey, ImmutableArray<ShopOffer>>(); var seen = new HashSet<ShopOffer>(SameExchange.Comparer);
        foreach (var offer in offers)
            if (seen.Add(offer)) known[offer.Received[0].Asset] = known.TryGetValue(offer.Received[0].Asset, out var others) ? others.Add(offer) : [offer];
        // Hundreds of lines under one item, so they are added at once.
        foreach (var group in (cards ?? []).Where(seen.Add).GroupBy(card => card.Received[0].Asset).ToArray()) known[group.Key] = [.. known.TryGetValue(group.Key, out var others) ? others : [], .. group];
        return known;
    }

    /// <summary>The same parts on both sides, in any order, under the same first item. No part is twice in a valid line.</summary>
    private sealed class SameExchange : IEqualityComparer<ShopOffer>
    {
        public static readonly SameExchange Comparer = new();
        public bool Equals(ShopOffer? x, ShopOffer? y) => ReferenceEquals(x, y) || x is not null && y is not null && x.Received[0].Asset == y.Received[0].Asset && Same(x.Costs, y.Costs) && Same(x.Received, y.Received);
        public int GetHashCode(ShopOffer offer) => HashCode.Combine(Sum(offer.Costs), Sum(offer.Received));
        private static bool Same(ImmutableArray<TradePart> left, ImmutableArray<TradePart> right)
        {
            if (left.Length != right.Length) return false;
            foreach (var part in left) if (!right.Contains(part)) return false;
            return true;
        }
        private static int Sum(ImmutableArray<TradePart> parts) { var sum = 0; foreach (var part in parts) sum = unchecked(sum + part.GetHashCode()); return sum; }
    }
}

/// <summary>One side of an exchange at a shop. The game does not say what was paid, but the wallet, the bags and the price table agree exactly:
/// everything the shop takes left, and everything it gives arrived, within one second.</summary>
public sealed record ShopTrade(ObservationId Id, Guid Receipt, ShopOffer Offer, long Units, ImmutableArray<TradeSide> Sides, AssetKey Asset, string Quantity,
    DateTimeOffset ObservedAt, long MonotonicTicks) : ISidedEvidence
{
    FlowCause ISidedEvidence.Cause => Named;
    private FlowCause Named => Offer.Shop switch { ShopOffers.CardCounter => FlowCause.CardSale, ShopOffers.PointCounter => FlowCause.PointExchange, _ => FlowCause.ItemExchange };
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
        var evidence = Offer.Shop == ShopOffers.PointCounter ? $"person who gives points for gil={Offer.Shop}; the character was talking to this person, gil left and points arrived within a second; estimated, not a server transaction receipt" :
            $"shop={Offer.Shop}; units={Units}; everything that this line of the price table takes and gives changed within a second; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [.. MarketListing.Values(quantity, Asset).OrderBy(row => row.Domain.ToString(), StringComparer.Ordinal).Select((row, i) => new FlowLeg(row.Domain, Asset, row.Value.Name, row.Value.IsCurrency, CauseLogContracts.Kind(Named, row.Value.After < row.Value.Before),
                Math.Abs(row.Value.After - row.Value.Before!.Value), Confidence.Estimated, true, evidence, row.Value.After < row.Value.Before, Receipt, i, Named, quantity.Id.ToString(), Id.ToString()))]);
    }
}

/// <summary>Looks for exchanges among the changes of the last seconds. A change that a message of the game already explains is left alone.</summary>
public sealed class ShopTradeTracker(long ticksPerSecond)
{
    private sealed record Part(CaptureEnvelope Quantity, AssetKey Asset, long Change) { public long Ticks => Quantity.MonotonicTicks; public bool Used { get; set; } }
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<Part> parts = [];
    private readonly List<(AssetKey Asset, bool Obtained, long Ticks)> told = [];

    private long? buying;

    public int Found { get; private set; }
    public void Reset() { parts.Clear(); told.Clear(); buying = null; }

    /// <summary>Every frame while the character talks to the person who gives points for gil.</summary>
    public void Buying(long ticks) => buying = ticks;

    /// <param name="obtained">The message only says that the item was received, which every exchange also does.</param>
    public void Told(AssetKey asset, bool obtained, long ticks) { if (told.Count >= 256) told.RemoveAt(0); told.Add((asset, obtained, ticks)); }

    public void Changed(CaptureEnvelope quantity)
    {
        if (!ReadEvidence.Changed(quantity) || parts.Count > 512) return;
        foreach (var asset in quantity.Updates.SelectMany(update => update.Values).Where(value => value.Before != value.After && value.Asset is { Namespace: AssetNamespace.Item, Id: > 1 }).Select(value => value.Asset).Distinct().Take(64))
            if (ItemNotice.Change(quantity, asset) is { } change and not 0) parts.Add(new(quantity, asset, change));
        if (buying is { } at && quantity.MonotonicTicks - at <= 2 * frequency && ReadEvidence.Wallet(quantity) is { } wallet && wallet.After < wallet.Before) parts.Add(new(quantity, ServicePrices.Gil, wallet.After - wallet.Before!.Value));
    }

    public ImmutableArray<ShopTrade> Take(long ticks, IReadOnlyDictionary<AssetKey, ImmutableArray<ShopOffer>> offers, Func<ObservationId> next)
    {
        if (parts.Count == 0 && told.Count == 0) return [];
        var result = ImmutableArray.CreateBuilder<ShopTrade>();
        // The other sides and the messages have a second to come.
        foreach (var came in parts.Where(part => part.Change > 0 && ticks - part.Ticks >= frequency * 5 / 4).ToArray())
        {
            if (came.Used) continue;
            if (Bought(came) is { } sold)
            {
                sold.Used = came.Used = true;
                if (Explained(sold) is not null || Explained(came) is false) continue;
                var exchange = new ShopOffer(ShopOffers.PointCounter, [new(sold.Asset, -sold.Change)], [new(came.Asset, came.Change)]); if (!exchange.IsValid) continue;
                Found++; ImmutableArray<TradeSide> both = [new(sold.Asset, sold.Change, sold.Quantity.Id.ToString()), new(came.Asset, came.Change, came.Quantity.Id.ToString())];
                foreach (var side in new[] { sold, came }.Where(side => Explained(side) is null)) result.Add(new(next(), Guid.NewGuid(), exchange, 1, both, side.Asset, side.Quantity.Id.ToString(), side.Quantity.ObservedAt, side.Ticks));
                continue;
            }
            if (!offers.TryGetValue(came.Asset, out var known)) continue;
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

    // Gil that left beside these points while the character was talking to the person who gives them. Two of either leave it unknown.
    private Part? Bought(Part came) => came.Asset == ServicePrices.Points && Near(came, ServicePrices.Gil, -1) is [var gil] && Near(came, ServicePrices.Points, 1) is [_] ? gil : null;
    private Part[] Near(Part came, AssetKey asset, int direction) => [.. parts.Where(part => !part.Used && part.Asset == asset && Math.Sign(part.Change) == direction && Math.Abs(part.Ticks - came.Ticks) <= frequency)];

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
