using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

/// <summary>When gil or points are the price of the person who was spoken to, when a card was sold, and when each stays unknown. Synthetic numbers only.</summary>
internal static class ServicePaymentChecks
{
    private const long Second = 1000; private const ulong Self = 9976; private const uint Captain = 1003584, Porter = 1000136, Seller = 1010445, Opponent = 1010479, Teller = 1042654;
    private static readonly DateTimeOffset At = new(2027, 1, 2, 15, 23, 0, TimeSpan.Zero);
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly AssetKey Gil = ServicePrices.Gil, Points = ServicePrices.Points, Ifrit = new(AssetNamespace.Item, 9811), Other = new(AssetNamespace.Item, 9773);
    private static readonly Dictionary<uint, ServicePrice[]> Prices = new()
    {
        [Captain] = [new(FlowCause.PaidTravel, 40, 129), new(FlowCause.PaidTravel, 40, 135), new(FlowCause.PaidTravel, 80, 138)],
        [Porter] = [new(FlowCause.ChocoboPorter, 15), new(FlowCause.ChocoboPorter, 30), new(FlowCause.PaidTravel, 80, 148), new(FlowCause.ChocoboPorter, 90), new(FlowCause.PaidTravel, 90, 148)],
        [Seller] = [new(FlowCause.LotteryTicket, 10)], [Opponent] = [new(FlowCause.CardMatch, 20)], [Teller] = [new(FlowCause.EventFee, 100)],
    };
    private static long made;
    private static ObservationId Next() => new(Session.Id, CauseLogContracts.LogSource, ++made);
    private static ObservationId Flow() => new(Session.Id, CauseLogContracts.FlowSource, ++made);

    private static CaptureEnvelope Own(AssetKey asset, long before, long after, long ticks = 10_000, uint? crossed = null)
    {
        var points = asset == Points; LedgerDomain domain = new("character", Self, asset == Gil ? 2000 : points ? CharacterCurrencyProjector.WalletContainer(29) : 0);
        ImmutableArray<FlowLeg> flows = asset == Gil ? [new(domain, Gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - before), Confidence.Unclassified, true, "synthetic" + (crossed is null ? "" : CharacterInventoryProjector.CrossingEvidence), after < before)] : [];
        return new(Session.Character, new(Session.Id, points ? CharacterCurrencyProjector.Source : CharacterInventoryProjector.Source, ++made), At.AddMilliseconds(ticks), ticks, "offline/v1", "synthetic",
            [new(domain, 1, false, true, [new(asset, "Item", asset == Gil || points, before, after)])], flows) { Place = new(crossed ?? 128) };
    }
    private static ServiceTracker With(uint person, long ticks = 9900) { var t = new ServiceTracker(Second); if (person != 0) t.Here(person, ticks); t.Here(0, ticks + 10); return t; }
    private static ImmutableArray<(CaptureEnvelope Quantity, ServicePayment Proof)> After(ServiceTracker t, CaptureEnvelope q, long wait = 1300) { t.Changed(q); return t.Take(q.MonotonicTicks + wait, id => Prices.GetValueOrDefault(id, []), Next); }

    public static void Run(Action<bool, string> check) { Payments(check); Ways(check); Cards(check); Lotteries(check); Exchanges(check); }

    // The message about points never says why they came. Only the person who pays out one lottery tells it.
    private static void Lotteries(Action<bool, string> check)
    {
        IReadOnlyList<ServicePrice> daily = [new(FlowCause.LotteryTicket, 10)], weekly = [new(FlowCause.WeeklyLottery, 0)];
        check(ServicePrices.Lottery(daily) == FlowCause.LotteryTicket && ServicePrices.Lottery(weekly) == FlowCause.WeeklyLottery && ServicePrices.Lottery(null) is null && ServicePrices.Lottery([]) is null && ServicePrices.Lottery(Prices[Opponent]) is null && ServicePrices.Lottery([.. daily, .. weekly]) is null && ServicePrices.Lottery([.. daily, new(FlowCause.CardMatch, 5)]) is null, "A person with several services, or with none, pays out a lottery.");
        var talk = With(Seller, 9900); check(talk.With(10_500) == Seller && talk.With(11_000) == 0 && With(0).With(9900) == 0, "The person counts too long, or without a talk."); talk.Away(10_100); talk.Here(0, 10_200); check(talk.With(10_300) == 0, "The person counts in another area.");
        ImmutableArray<ItemNotice> Look(CaptureEnvelope q, params (uint Id, long Count, FlowCause? Lottery, uint Person)[] said) { var t = new ItemNoticeTracker(Second); foreach (var one in said) t.Obtained(one.Id, Points, one.Count, 9950, one.Lottery, one.Person); t.Changed(q); return t.Take(10_000, Next); }
        foreach (var (cause, id) in new[] { (FlowCause.LotteryTicket, 4765u), (FlowCause.WeeklyLottery, 11598u) })
        {
            var q = Own(Points, 1000, 1119); var won = Look(q, (id, 119, cause, Seller)); check(won is [{ Outward: false, Person: Seller } one] && one.Cause == cause && one.Build(q, Flow()).Flows is [{ Kind: FlowKind.Acquisition, IsOutflow: false, Quantity: 119, Confidence: Confidence.Estimated } leg] && leg.Cause == cause, "What a lottery paid out has no name: " + cause);
            check(ReadEvidence.Read(won[0].Original(Session.Character)) is ItemNotice { Person: Seller } read && read.Cause == cause && read.Matches(q), "A prize cannot be read again: " + cause);
            check(Look(q, (id, 119, null, 0)) is [{ Cause: FlowCause.CurrencyObtained, Person: 0 } plain] && !plain.Original(Session.Character).Evidence.Contains("Person") && Look(q, (id, 118, cause, Seller)).IsEmpty && Look(q, (id, 119, FlowCause.CardMatch, Seller)) is [{ Cause: FlowCause.CurrencyObtained }], "Points without that person, or another number, became a prize: " + cause);
            check(!(won[0] with { Person = 0 }).IsValid() && !(won[0] with { Outward = true }).IsValid() && !(won[0] with { Asset = new(AssetNamespace.Item, 28) }).IsValid() && !(won[0] with { Parts = [new(657, 119)] }).IsValid() && !(won[0] with { Cause = FlowCause.CurrencyObtained }).IsValid() && !(won[0] with { Cause = FlowCause.CardMatch }).IsValid(), "A false prize is valid: " + cause);
        }
        check(Look(Own(Points, 1000, 1200), (4765, 100, FlowCause.LotteryTicket, Seller), (4765, 100, null, 0)).IsEmpty, "A prize and other points in one record became one thing.");
        var ticket = Own(Points, 1000, 900); var bought = Look(ticket, (ItemNotice.WeeklyTicket, 100, null, 0)); check(bought is [{ Cause: FlowCause.WeeklyLottery, Outward: true, Person: 0 } paid] && paid.Build(ticket, Flow()).Flows is [{ Kind: FlowKind.Expenditure, IsOutflow: true, Quantity: 100 }], "A weekly ticket has no name.");
        check(Look(ticket, (ItemNotice.WeeklyTicket, 120, null, 0)).IsEmpty && Look(Own(Points, 1000, 1100), (ItemNotice.WeeklyTicket, 100, null, 0)).IsEmpty && ItemNotice.Only(ItemNotice.WeeklyTicket) && !(bought[0] with { Cause = FlowCause.LotteryTicket }).IsValid() && !(bought[0] with { Cause = FlowCause.CurrencyObtained, Outward = false }).IsValid() && !(bought[0] with { Parts = [new(4765, 100)] }).IsValid(), "Something else became a weekly ticket.");
        var both = Own(Points, 1000, 1119); var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(both); matcher.AddMove(Look(both, (4765, 119, FlowCause.LotteryTicket, Seller))[0]); check(matcher.Advance(both.MonotonicTicks + 2000) is [{ ContractVersion: ItemNotice.Version, Flows: [{ Cause: FlowCause.LotteryTicket }] }], "A prize was not matched.");
    }

    // Points for gil: one person, one wallet that got less, and one that got more.
    private static void Exchanges(Action<bool, string> check)
    {
        check(ServicePrices.SellsPoints([new(FlowCause.PointExchange, 0)]) && !ServicePrices.SellsPoints(null) && !ServicePrices.SellsPoints([]) && !ServicePrices.SellsPoints(Prices[Seller]) && !ServicePrices.SellsPoints([new(FlowCause.PointExchange, 0), new(FlowCause.LotteryTicket, 10)]), "Another person gives points for gil.");
        ImmutableArray<ShopTrade> Look(Action<ShopTradeTracker>? told, long? talked, params CaptureEnvelope[] own) { var t = new ShopTradeTracker(Second); if (talked is { } at) t.Buying(at); foreach (var q in own) t.Changed(q); told?.Invoke(t); return t.Take(12_000, ShopOffers.Index([], [ShopOffers.Card(9811, 500)!]), Next); }
        void Message(ShopTradeTracker t) => t.Told(Points, true, 10_050);
        var gave = Own(Gil, 9000, 4000); var got = Own(Points, 10, 510, 10_020); var one = Look(Message, 9990, gave, got);
        check(one is [{ Units: 1 } trade] && trade.Asset == Gil && trade.Lead == gave.Id.ToString() && ((ISidedEvidence)trade).Cause == FlowCause.PointExchange && trade.Sides.Select(side => side.Change).SequenceEqual([-5000L, 500]) && trade.Build(gave, Flow()) is { IsValid: true, Flows: [{ Cause: FlowCause.PointExchange, Kind: FlowKind.Expenditure, Quantity: 5000, IsOutflow: true, Confidence: Confidence.Estimated }] }, "Gil for points is not an exchange.");
        check(Look(null, 9990, got, gave) is { Length: 2 } sides && sides.Single(side => side.Asset == Points).Build(got, Flow()).Flows is [{ Kind: FlowKind.Acquisition, Quantity: 500, Cause: FlowCause.PointExchange }], "An exchange without a message, or in the other order, is not one.");
        check(ReadEvidence.Read(one[0].Original(Session.Character)) is ShopTrade read && read.Matches(gave) && read.Sides.SequenceEqual(one[0].Sides), "An exchange of gil cannot be read again.");
        check(Look(Message, null, gave, got).IsEmpty && Look(Message, 7900, gave, got).IsEmpty, "Without talking to the person gil became points.");
        check(Look(Message, 9990, gave).IsEmpty && Look(Message, 9990, got).IsEmpty && Look(Message, 9990, gave, Own(Points, 10, 510, 11_100)).IsEmpty && Look(Message, 9990, Own(Gil, 4000, 9000), got).IsEmpty && Look(Message, 9990, gave, Own(Points, 510, 10)).IsEmpty, "One side alone, or both in one direction, is an exchange.");
        check(Look(Message, 9990, Own(Gil, 9000, 3999), got).IsEmpty && Look(Message, 9990, gave, Own(Gil, 4000, 3500, 10_010), got).IsEmpty && Look(Message, 9990, gave, got, Own(Points, 510, 1010, 10_030)).IsEmpty, "A broken price, or several changes at once, is an exchange.");
        check(Look(t => { Message(t); t.Told(Gil, false, 10_000); }, 9990, gave, got).IsEmpty && Look(t => t.Told(Points, false, 10_000), 9990, gave, got).IsEmpty, "Gil that the game explained itself became an exchange.");
        var reset = new ShopTradeTracker(Second); reset.Buying(9990); reset.Reset(); reset.Changed(gave); reset.Changed(got); check(reset.Take(12_000, ShopOffers.Index([]), Next).IsEmpty, "The talk counts for another character.");
        var offer = one[0].Offer; check(!(offer with { Shop = 7 }).IsValid && !(offer with { Costs = [new(Points, 5000)] }).IsValid && !(offer with { Received = [new(Ifrit, 500)] }).IsValid && !(offer with { Received = [new(Points, 499)] }).IsValid && !(offer with { Costs = [] }).IsValid && !(offer with { Costs = default }).IsValid, "Gil is a price somewhere else.");
    }


    private static void Payments(Action<bool, string> check)
    {
        check(After(With(Teller), Own(Gil, 1000, 800)).IsEmpty && After(With(Teller), Own(Points, 1000, 900)).IsEmpty && After(With(0), Own(Gil, 1000, 900)).IsEmpty && After(With(Teller, 7000), Own(Gil, 1000, 900)).IsEmpty && After(With(Teller), Own(Gil, 1000, 1100)).IsEmpty, "Another amount, wallet or moment became the price of an event.");
        foreach (var (person, asset, price, cause) in new[] { (Captain, Gil, 80L, FlowCause.PaidTravel), (Captain, Gil, 40L, FlowCause.PaidTravel), (Porter, Gil, 15L, FlowCause.ChocoboPorter), (Porter, Gil, 80L, FlowCause.PaidTravel), (Seller, Points, 10L, FlowCause.LotteryTicket), (Opponent, Points, 20L, FlowCause.CardMatch), (Teller, Gil, 100L, FlowCause.EventFee) })
        {
            var q = Own(asset, 1000, 1000 - price); var found = After(With(person), q);
            check(found is [var only] && only.Quantity == q && only.Proof is { Territory: 0 } proof && proof.Cause == cause && proof.Person == person && proof.Amount == price && ((IReadEvidence)proof).Explains == asset, "A listed price was not found: " + cause);
            var built = found[0].Proof.Build(q, Flow()); check(built.IsValid && built.Flows is [{ Kind: FlowKind.Expenditure, IsOutflow: true, Confidence: Confidence.Estimated } leg] && leg.Quantity == price && leg.Asset == asset && leg.Cause == cause, "A payment is stored in another way: " + cause);
            check(ReadEvidence.Read(found[0].Proof.Original(Session.Character)) is ServicePayment read && read == found[0].Proof && ReadEvidence.IsOriginal(ServicePayment.Contract) && ReadEvidence.IsClassification(ServicePayment.Version), "A payment cannot be read again: " + cause);
            var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(q); matcher.AddMove(found[0].Proof); check(matcher.Advance(q.MonotonicTicks + 2000) is [{ ContractVersion: ServicePayment.Version }], "A payment was not matched: " + cause);
        }
        check(After(With(Captain), Own(Gil, 1000, 959)).IsEmpty && After(With(Captain), Own(Gil, 1000, 1040)).IsEmpty && After(With(Seller), Own(Points, 1000, 1010)).IsEmpty, "Another amount, or something that came in, became a payment.");
        check(After(With(Porter), Own(Gil, 1000, 990)).IsEmpty && After(With(Seller), Own(Gil, 1000, 990)).IsEmpty && After(With(Captain), Own(Points, 1000, 960)).IsEmpty, "The price of another person, or in another currency, was taken.");
        check(After(With(0), Own(Gil, 1000, 960)).IsEmpty && After(With(1_000_001), Own(Gil, 1000, 960)).IsEmpty && After(With(Captain, 7900), Own(Gil, 1000, 960)).IsEmpty, "Without talking to the person, or long after, gil became a payment.");
        check(After(With(Porter), Own(Gil, 1000, 910)).IsEmpty, "Two services at one price were told apart.");
        // The message of the game counts, before and after the gil. Points have no such message.
        var early = With(Captain); early.Told(9800); var later = With(Captain); var sold = Own(Gil, 1000, 960); later.Changed(sold); check(later.Take(10_500, _ => Prices[Captain], Next).IsEmpty, "A payment was named before a message could come."); later.Told(11_000);
        check(After(early, Own(Gil, 1000, 960)).IsEmpty && later.Take(11_300, _ => Prices[Captain], Next).IsEmpty, "Gil that the game explained itself became a payment.");
        var old = With(Captain); old.Told(6000); check(After(old, Own(Gil, 1000, 960)).Length == 1, "An old message hides a payment.");
        // The prices are read in the background.
        var slow = With(Captain); slow.Changed(sold); check(slow.Take(11_300, _ => null, Next).IsEmpty && slow.Take(14_000, _ => Prices[Captain], Next).Length == 1 && slow.Take(14_010, _ => Prices[Captain], Next).IsEmpty && slow is { Payments: 1, Found: 1 }, "A payment did not wait for its price, or was used twice.");
        var never = With(Captain); never.Changed(sold); check(never.Take(80_000, _ => null, Next).IsEmpty && never.Take(80_001, _ => Prices[Captain], Next).IsEmpty, "A payment without a price waits for ever.");
        var reset = With(Captain); reset.Changed(sold); reset.Reset(); check(reset.Take(11_300, _ => Prices[Captain], Next).IsEmpty, "Another character got the payment.");
        var good = After(With(Captain), sold)[0].Proof;
        check(!(good with { Cause = FlowCause.Teleport }).IsValid() && !(good with { Person = 0 }).IsValid() && !(good with { Amount = 0 }).IsValid() && !(good with { Cause = FlowCause.ChocoboPorter, Territory = 129 }).IsValid() &&
            !(good with { Amount = 41 }).Matches(sold) && !(good with { Territory = 129 }).Matches(sold) && !(good with { Cause = FlowCause.CardMatch }).Matches(sold) && !good.Matches(Own(Gil, 1000, 960)), "A false payment is valid.");
        check(ServicePrices.Asset(FlowCause.Teleport) is null && Enum.GetValues<FlowCause>().Count(cause => ServicePrices.Asset(cause) is not null) == 6, "Another source became a service.");
    }

    private static void Ways(Action<bool, string> check)
    {
        // Spoken to at 10 s, the area changes, and the wallet is read at the place of arrival.
        ServiceTracker Trip(uint person, long leaves = 12_000) { var t = With(person, 10_000); t.Away(leaves); t.Away(leaves + 500); t.Here(0, leaves + 5000); return t; }
        CaptureEnvelope Arrived(long price, uint place) => Own(Gil, 1000, 1000 - price, 18_000, place);
        var way = After(Trip(Captain), Arrived(40, 135)).Single().Proof; check(way is { Cause: FlowCause.PaidTravel, Territory: 135 } && After(Trip(Captain), Arrived(40, 129)) is [{ Proof.Territory: 129 }], "A way that was paid while the area changed is unknown.");
        check(After(Trip(Captain), Arrived(40, 138)).IsEmpty && After(Trip(Captain), Arrived(80, 129)).IsEmpty && After(Trip(Captain), Arrived(40, 999)).IsEmpty, "The price of a way to another place was taken.");
        check(After(Trip(Porter), Arrived(15, 148)) is [{ Proof: { Cause: FlowCause.ChocoboPorter, Territory: 0 } ride }] && ride.Amount == 15, "A ride into another area is unknown.");
        check(After(Trip(Captain, 16_000), Arrived(40, 135)).IsEmpty && After(Trip(0), Arrived(40, 135)).IsEmpty, "An area change long after the talk was a paid way.");
        var second = Trip(Captain); second.Away(20_000); second.Here(0, 25_000); check(After(second, Arrived(40, 135)).IsEmpty, "The talk counts for the area change after the next one.");
        var twice = Trip(Captain); check(After(twice, Arrived(40, 135)).Length == 1 && After(twice, Arrived(40, 135)).IsEmpty, "One way was paid twice.");
        var match = new ServiceTracker(Second); match.Here(Seller, 10_000); match.Away(12_000); match.Here(0, 15_000); check(After(match, Arrived(10, 135)).IsEmpty, "A lottery ticket was paid while the area changed.");
        // Seen before the area changed, and proven only after it.
        var before = With(Captain); var q = Own(Gil, 1000, 960); before.Changed(q); before.Away(10_600); before.Here(0, 30_000); check(before.Take(30_000, _ => Prices[Captain], Next) is [{ Proof: { Territory: 0, Cause: FlowCause.PaidTravel } }], "A way that was paid right before the area changed was forgotten.");
        check(!(way with { Territory = 129 }).Matches(Arrived(40, 135)) && !(way with { Territory = 0 }).Matches(Arrived(40, 135)), "A way without its place of arrival is proven.");
    }

    private static void Cards(Action<bool, string> check)
    {
        var card = ShopOffers.Card(9811, 500)!; var cheap = ShopOffers.Card(9773, 100)!; var offers = ShopOffers.Index([], [card, cheap, card]);
        check(offers[Points].Length == 2 && ShopOffers.Card(9811, 0) is null && ShopOffers.Card(29, 5) is null, "The prices of the cards are wrong.");
        ImmutableArray<ShopTrade> Look(Action<ShopTradeTracker>? told, params CaptureEnvelope[] own) { var t = new ShopTradeTracker(Second); foreach (var q in own) t.Changed(q); told?.Invoke(t); return t.Take(12_000, offers, Next); }
        void Message(ShopTradeTracker t) => t.Told(Points, true, 10_050);
        // The sale of the user's screenshot: one card, 500 points, and a message that only says that points were received.
        var gave = Own(Ifrit, 1, 0); var got = Own(Points, 4000, 4500, 10_020); var one = Look(Message, gave, got);
        check(one is [{ Units: 1 } sale] && sale.Asset == Ifrit && sale.Lead == gave.Id.ToString() && ((ISidedEvidence)sale).Cause == FlowCause.CardSale && sale.Build(gave, Flow()).Flows is [{ Cause: FlowCause.CardSale, Kind: FlowKind.Conversion, Quantity: 1, IsOutflow: true }], "A sold card is not a sale.");
        check(Look(null, gave, got).Length == 2 && Look(Message, Own(Ifrit, 3, 0), Own(Points, 0, 1500)) is [{ Units: 3 }] && Look(Message, Own(Other, 5, 0), Own(Points, 0, 500)) is [{ Units: 5 } five] && five.Asset == Other, "Several cards, or a sale without a message, are not a sale.");
        check(Look(Message, gave, Own(Points, 0, 400)).IsEmpty && Look(Message, Own(Ifrit, 2, 0), got).IsEmpty && Look(Message, got).IsEmpty && Look(Message, gave, Own(Points, 500, 0)).IsEmpty && Look(Message, gave, Own(Points, 0, 500, 11_200)).IsEmpty, "Something else became the sale of a card.");
        check(Look(t => { Message(t); t.Told(Ifrit, false, 10_000); }, gave, got).IsEmpty, "A card that the game explained itself became a sale.");
        var book = new ShopOffer(7, [new(Points, 500)], [new(Ifrit, 1)]); var bought = ShopOffers.Index([book], [card]); var t = new ShopTradeTracker(Second); t.Changed(Own(Points, 500, 0)); t.Changed(Own(Ifrit, 0, 1)); var buy = t.Take(12_000, bought, Next); check(buy.Length == 2 && buy.All(side => ((ISidedEvidence)side).Cause == FlowCause.ItemExchange), "A card that was bought became a sale.");
    }
}
