using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>What one person of the game takes for one service. Territory: where a paid way leads. Amount zero: the person only has to do with it, and nothing is a listed price.</summary>
public readonly record struct ServicePrice(FlowCause Cause, long Amount, uint Territory = 0);

public static class ServicePrices
{
    /// <summary>The handlers of the game data by which a person melds materia and sells the daily lottery tickets.</summary>
    public const uint Melding = 0xB0165, DailyLottery = 0x250000, WeeklySale = 0x260000, WeeklyPrize = 0x260001;
    /// <summary>A talk of a seasonal event states its price in its own data, under this name. Other talks use the word for something else.</summary>
    public const string EventTalk = "Fes", EventPrice = "LOC_PRICE";
    /// <summary>The one price that no table names. It was seen in the game.</summary>
    public const long LotteryTicket = 10;
    public static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Points = new(AssetNamespace.Item, 29);

    /// <summary>What is paid with. Null: not a service of a person.</summary>
    public static AssetKey? Asset(FlowCause cause) => cause switch
    {
        FlowCause.PaidTravel or FlowCause.ChocoboPorter or FlowCause.MeldFee or FlowCause.EventFee => Gil,
        FlowCause.LotteryTicket or FlowCause.CardMatch => Points, _ => null,
    };

    public static bool IsLottery(FlowCause cause) => cause is FlowCause.LotteryTicket or FlowCause.WeeklyLottery;
    /// <summary>The one lottery of this person. Null: none, still being read, or the person also does something else for points.</summary>
    public static FlowCause? Lottery(IReadOnlyList<ServicePrice>? person) => person is { Count: 1 } && IsLottery(person[0].Cause) ? person[0].Cause : null;
    /// <summary>The person gives points for gil and does nothing else.</summary>
    public static bool SellsPoints(IReadOnlyList<ServicePrice>? person) => person is [{ Cause: FlowCause.PointExchange }];

    /// <summary>What a record took from the wallet that the service is paid from. Null: unclear.</summary>
    internal static long? Spent(CaptureEnvelope quantity, AssetKey asset) =>
        (asset == Gil ? ReadEvidence.Wallet(quantity) is { } wallet ? wallet.After - wallet.Before!.Value : null : ItemNotice.Change(quantity, asset)) is { } change and < 0 ? -change : null;
}

/// <summary>Gil or Gold Saucer points that left the wallet and are exactly what the person takes with whom the character was talking:
/// a paid way, a ride, melding, a seasonal event, a lottery ticket or a card match. The game does not say it, so this stays estimated.</summary>
public sealed record ServicePayment(ObservationId Id, Guid Receipt, FlowCause Cause, uint Person, long Amount, uint Territory, string Quantity, DateTimeOffset ObservedAt, long MonotonicTicks) : IReadEvidence
{
    public const string Contract = "service-payment/v1", Version = "quantity-service-payment/v1";
    AssetKey IReadEvidence.Explains => ServicePrices.Asset(Cause)!.Value;
    string IReadEvidence.Classification => Version;

    /// <summary>The territory is where a paid way ended. Zero: the payment was seen before the area changed.</summary>
    public bool IsValid() => Id.IsValid && Id.Source == CauseLogContracts.LogSource && Receipt != Guid.Empty && MonotonicTicks >= 0 && Quantity is { Length: > 0 and <= 160 } &&
        ServicePrices.Asset(Cause) is not null && Person > 0 && Amount is > 0 and <= RetainerGilMove.MaximumGil && (Territory == 0 || Cause == FlowCause.PaidTravel && Territory <= ushort.MaxValue);

    public bool Matches(CaptureEnvelope quantity) => IsValid() && quantity.Id.Session == Id.Session && quantity.Id.ToString() == Quantity &&
        ServicePrices.Spent(quantity, ServicePrices.Asset(Cause)!.Value) == Amount && Fits(quantity, Cause, Territory);

    /// <summary>Only a way or a ride can be paid while the area changes, and a way must then end where it leads.</summary>
    internal static bool Fits(CaptureEnvelope quantity, FlowCause cause, uint territory) => GilPayment.Crossed(quantity)
        ? cause == FlowCause.ChocoboPorter || cause == FlowCause.PaidTravel && territory > 0 && quantity.Place?.Territory == territory : territory == 0;

    public CaptureEnvelope Original(CharacterKey character) => ReadEvidence.Save(this, character, Contract);

    public CaptureEnvelope Build(CaptureEnvelope quantity, ObservationId id)
    {
        if (!Matches(quantity)) throw new ArgumentException("The wallet change is not this payment.", nameof(quantity));
        var asset = ServicePrices.Asset(Cause)!.Value; var (domain, value) = MarketListing.Values(quantity, asset).Single();
        var evidence = $"cause={Cause}; person={Person}; the character was talking to this person, and exactly the listed price was paid; estimated, not a server transaction receipt";
        return new(quantity.Character, id, quantity.ObservedAt, quantity.MonotonicTicks, Version, evidence, [],
            [new(domain, asset, value.Name, true, FlowKind.Expenditure, Amount, Confidence.Estimated, true, evidence, true, Receipt, 0, Cause, quantity.Id.ToString(), Id.ToString())]);
    }
}

/// <summary>Remembers with whom the character talks, and compares what then leaves the wallet with what that person takes.
/// An area change does not end it, because a way is often paid right before it.</summary>
public sealed class ServiceTracker(long ticksPerSecond)
{
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly List<(CaptureEnvelope Quantity, uint Person, AssetKey Asset, long Amount)> open = [];
    private readonly List<long> told = [];
    private uint person, left;
    private long spoke;
    private bool away;

    public int Payments { get; private set; }
    public int Found { get; private set; }
    public void Reset() { open.Clear(); told.Clear(); person = left = 0; away = false; }

    /// <summary>Every frame while the character can be read. Zero: talking to nobody.</summary>
    public void Here(uint talking, long ticks) { away = false; if (talking != 0) { person = talking; spoke = ticks; } }

    /// <summary>The person of the last second. Zero: nobody.</summary>
    public uint With(long ticks) => person != 0 && !away && ticks - spoke <= frequency ? person : 0;

    /// <summary>Every frame while another area loads. Only who was spoken to right before it can have taken the character there.</summary>
    public void Away(long ticks)
    {
        if (away) return;
        away = true; left = person != 0 && ticks - spoke <= 5 * frequency ? person : 0; person = 0;
    }

    /// <summary>The game itself told where gil went.</summary>
    public void Told(long ticks) { if (told.Count >= 64) told.RemoveAt(0); told.Add(ticks); }

    public void Changed(CaptureEnvelope quantity)
    {
        uint who;
        if (GilPayment.Crossed(quantity)) { who = left; left = 0; } else who = quantity.MonotonicTicks - spoke <= 2 * frequency ? person : 0;
        if (who == 0 || open.Count >= 16) return;
        foreach (var asset in new[] { ServicePrices.Gil, ServicePrices.Points })
            if (ServicePrices.Spent(quantity, asset) is { } amount) { Payments++; open.Add((quantity, who, asset, amount)); }
    }

    /// <param name="prices">What a person takes. Null: still being read.</param>
    public ImmutableArray<(CaptureEnvelope Quantity, ServicePayment Proof)> Take(long ticks, Func<uint, IReadOnlyList<ServicePrice>?> prices, Func<ObservationId> next)
    {
        if (open.Count == 0) { told.RemoveAll(at => ticks - at > 5 * frequency); return []; }
        var result = ImmutableArray.CreateBuilder<(CaptureEnvelope, ServicePayment)>();
        // A message about the gil can come a moment after it.
        foreach (var paid in open.Where(row => ticks - row.Quantity.MonotonicTicks >= frequency * 5 / 4).ToArray())
        {
            var known = prices(paid.Person);
            if (known is null && ticks - paid.Quantity.MonotonicTicks < 60 * frequency) continue;
            open.Remove(paid);
            if (known is null || paid.Asset == ServicePrices.Gil && told.Any(at => Math.Abs(at - paid.Quantity.MonotonicTicks) <= frequency * 5 / 4)) continue;
            var arrived = GilPayment.Crossed(paid.Quantity); var place = arrived ? paid.Quantity.Place?.Territory ?? 0 : 0;
            // Two services of one person at one price leave it unknown.
            var fits = known.Where(price => price.Amount == paid.Amount && ServicePrices.Asset(price.Cause) == paid.Asset &&
                ServicePayment.Fits(paid.Quantity, price.Cause, arrived && price.Cause == FlowCause.PaidTravel ? price.Territory : 0)).Select(price => price.Cause).Distinct().ToArray();
            if (fits is not [var cause]) continue;
            var proof = new ServicePayment(next(), Guid.NewGuid(), cause, paid.Person, paid.Amount, cause == FlowCause.PaidTravel ? place : 0, paid.Quantity.Id.ToString(), paid.Quantity.ObservedAt, paid.Quantity.MonotonicTicks);
            if (proof.Matches(paid.Quantity)) { Found++; result.Add((paid.Quantity, proof)); }
        }
        return result.ToImmutable();
    }
}
