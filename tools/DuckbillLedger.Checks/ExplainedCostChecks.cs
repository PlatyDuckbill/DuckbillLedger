using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

/// <summary>When gil is a teleport or a repair, when an item change is a market listing, and when each stays unknown. Synthetic numbers only.</summary>
internal static class ExplainedCostChecks
{
    private const long Second = 1000;
    private static readonly DateTimeOffset At = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Potion = new(AssetNamespace.Item, 4551, true), Sword = new(AssetNamespace.Item, 1601);
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, 78));

    public static void Run(Action<bool, string> check) { Teleport(check); Repair(check); Listing(check); Matching(check); }

    private static CaptureEnvelope Quantity(long sequence, long ticks, (long Before, long After)? gil, uint? crossed = null, params (int Container, AssetKey Asset, long Before, long After)[] items)
    {
        var armoury = items.Any(item => item.Container >= 3200); var source = armoury ? CharacterArmouryProjector.Source : CharacterInventoryProjector.Source;
        var updates = items.GroupBy(item => item.Container).Select(group => new DomainUpdate(new("character", 78, group.Key), 1, false, true, [.. group.Select(item => new BalanceValue(item.Asset, "Item", item.Asset.Id <= 19, item.Before, item.After))])).ToList();
        if (gil is { } wallet) updates.Add(new(new("character", 78, 2000), 1, false, true, [new(Gil, "Gil", true, wallet.Before, wallet.After)]));
        ImmutableArray<FlowLeg> flows = gil is { } change ? [new(new("character", 78, 2000), Gil, "Gil", true, FlowKind.Unknown, Math.Abs(change.After - change.Before), Confidence.Unclassified, true,
            crossed is null ? "synthetic" : "synthetic" + CharacterInventoryProjector.CrossingEvidence, change.After < change.Before)] : [];
        return new(Session.Character, new(Session.Id, source, sequence), At.AddMilliseconds(ticks), ticks, "offline", "synthetic", [.. updates], flows) { Place = new(crossed ?? 129) };
    }
    private static ObservationId Id(long sequence) => new(Session.Id, CauseLogContracts.LogSource, sequence);

    private static void Teleport(Action<bool, string> check)
    {
        (uint, long)[] prices = [(132, 210), (132, 260), (130, 999)];
        // Cast from 0 to 5 s, area change at 6 s, arrival at 12 s, and the wallet a second later.
        TeleportTracker Trip(float reached = 4.9f, long leaves = 6000, bool cast = true)
        {
            var t = new TeleportTracker(Second); t.Here(false, 0, 0, () => prices, 0); if (cast) { t.Here(true, 0.1f, 5, () => prices, 100); t.Here(true, reached, 5, () => [], 4900); t.Here(false, 0, 0, () => [], 5000); }
            t.Away(leaves); t.Away(leaves + 100); t.Here(false, 0, 0, () => [], leaves + 6000); return t;
        }
        bool Paid(TeleportTracker t, long cost, uint place = 132, bool crossed = true) => t.Paid(Quantity(1, 13_000, (9000, 9000 - cost), crossed ? place : null));
        check(Paid(Trip(), 210) && Paid(Trip(), 260), "The price of the place of arrival was not found.");
        check(!Paid(Trip(), 211) && !Paid(Trip(), 999) && !Paid(Trip(), -210), "Another price, the price of another place, or gil that came in became a teleport.");
        check(!Paid(Trip(), 210, 130) && Paid(Trip(), 999, 130), "The place of arrival does not decide the price.");
        check(!Paid(Trip(), 210, crossed: false), "Gil spent after the arrival became a teleport.");
        check(!Paid(Trip(cast: false), 210), "An area change without a teleport cast became a teleport.");
        check(!Paid(Trip(reached: 2f), 210) && !Paid(Trip(leaves: 16_000), 210), "A cancelled cast, or one long before the area change, became a teleport.");
        var twice = Trip(); check(Paid(twice, 210) && !Paid(twice, 210) && twice is { Casts: 1, Arrivals: 1, Found: 1 }, "One teleport was used twice.");
        var next = Trip(); next.Away(20_000); next.Here(false, 0, 0, () => [], 25_000); check(!Paid(next, 210), "A teleport was used for the area change after it.");
        var loading = Trip(); loading.Away(14_000); check(!Paid(loading, 210), "A price was used while another area loads.");
        var recast = Trip(); recast.Here(true, .1f, 5, () => [(132, 77)], 12_100); check(!Paid(recast, 210), "The old trip counts after a new cast began.");
        var reset = Trip(); reset.Reset(); check(!Paid(reset, 210), "Another character got the teleport.");
        var made = GilPayment.Of(Quantity(1, 13_000, (9000, 8790), 132), FlowCause.Teleport, Id(1));
        check(made is { WalletBefore: 9000, WalletAfter: 8790, Territory: 132 } && GilPayment.Of(Quantity(1, 13_000, (9000, 8790)), FlowCause.Teleport, Id(1)) is null && GilPayment.Of(Quantity(1, 13_000, (8790, 9000), 132), FlowCause.Teleport, Id(1)) is null,
            "The evidence of a teleport is wrong, or was made without an area change.");
    }

    private static void Repair(Action<bool, string> check)
    {
        RepairTracker Open(params (long? Total, long Ticks)[] seen) { var t = new RepairTracker(Second); foreach (var (total, ticks) in seen) t.Observe(total is { } value ? new RepairList(value) : null, ticks); return t; }
        CaptureEnvelope Pay(long cost, long ticks = 5000, uint? crossed = null) => Quantity(1, ticks, (9000, 9000 - cost), crossed);
        CaptureEnvelope? After(RepairTracker t, CaptureEnvelope q, long wait = 0) { t.Paid(q); return t.Take(q.MonotonicTicks + wait); }
        check(After(Open((840, 4000), (0, 4900)), Pay(840)) is not null, "Everything was repaired, and it stayed unknown.");
        check(After(Open((840, 4000), (600, 4900)), Pay(240)) is not null, "One repair of several stayed unknown.");
        var late = Open((840, 4900)); check(After(late, Pay(840)) is null, "A list that is only open explained gil."); late.Observe(new(0), 5400); check(late.Take(5400) is not null && late.Take(5410) is null, "The list changed a moment later, and it was lost or used twice.");
        var told = Open((840, 4900)); told.Told(4950); check(After(told, Pay(840)) is not null, "The notification and the whole total did not prove a repair.");
        var one = Open((840, 4900)); one.Told(4950); check(After(one, Pay(240)) is null, "A notification alone proved another amount.");
        var old = Open((840, 4900)); old.Told(2000); check(After(old, Pay(840)) is null, "An old notification proved a repair.");
        check(After(Open((840, 1000), (0, 1500), (null, 4900)), Pay(840)) is null, "A list from long ago explained gil.");
        check(After(Open((840, 2400), (0, 2600), (null, 4900)), Pay(840)) is null, "A list from more than two seconds before explained gil.");
        check(After(Open((0, 4000), (840, 4900)), Pay(840)) is null, "A total that went up proved a repair.");
        check(After(Open((840, 4000), (0, 4900)), Pay(841)) is null && After(Open((840, 4000), (0, 4900)), Pay(-840)) is null, "Another amount, or gil that came in, became a repair.");
        check(After(Open((840, 4000), (0, 4900)), Pay(840, crossed: 132)) is null && After(Open(), Pay(840)) is null, "Gil of an area change, or without a list, became a repair.");
        var expired = Open((840, 4900)); expired.Paid(Pay(840)); check(expired.Take(6100) is null, "A payment was not given up."); expired.Observe(new(0), 6200); check(expired.Take(6200) is null, "A list that changed too late counted.");
        // Every category at once: two payments, and the list goes on to the next category. The list window itself may be gone.
        foreach (var notices in new[] { true, false })
        {
            var every = new RepairTracker(Second); every.Observe(new(358, true, false, 1, 4), 3000); every.Observe(new(358, false, true, 1, 4), 4900); if (notices) every.Told(4950, 1388);
            every.Paid(Pay(358)); if (notices) check(every.Take(5000) is not null, "The first category stayed unknown."); every.Observe(new(536, false, true, 2, 6), 5200); if (!notices) check(every.Take(5200) is not null, "The first category stayed unknown when the list went on.");
            var second = Quantity(2, 7000, (8642, 8106)); if (notices) every.Told(6950, 1388); every.Observe(new(536, false, true, 2, 6), 6990); every.Paid(second); every.Observe(new(0, false, true, 3, 0), 7100);
            check(every.Take(7100) is { } last && last.Id == second.Id && every.Take(7110) is null && every.Found == 2, "The second category stayed unknown, or was used twice: " + notices);
            check(every.Steps.Contains("T358/1/0/1/4") && every.Steps.Contains("T536/0/1/2/6") && every.Steps.Contains("P358") && every.Steps.Contains("P536") && every.Steps.Contains("N1388") == notices && every.Steps.EndsWith('F'), "The steps of the repair are not in the report: " + every.Steps);
        }
        var elsewhere = Open((358, 4900), (536, 4950)); check(After(elsewhere, Pay(300)) is null && After(Open((358, 4900), (536, 4950)), Pay(536)) is null, "Another price, or one that is only shown, became a repair.");
        var many = new RepairTracker(Second); for (var i = 0; i < 500; i++) many.Observe(new(999_999_000 + i, true, true, i % 7, 140), i * 10); check(many.Steps.Length < 1600 && many.Steps.Split(' ').Length == 40, "The steps are not bounded: " + many.Steps.Length);
        var reset = Open((840, 4000), (0, 4900)); reset.Paid(Pay(840)); reset.Reset(); check(reset.Take(5000) is null, "A repair survived the loss of the view.");
        check(new uint[] { 1385, 1388, 4168 }.All(RepairTracker.IsNotice) && !new uint[] { 1386, 1387, 1394, 4169 }.Any(RepairTracker.IsNotice), "A failed repair counts as a repair.");
        check(GilPayment.Of(Pay(840), FlowCause.Repair, Id(1)) is { Territory: 0 } && GilPayment.Of(Pay(840, crossed: 132), FlowCause.Repair, Id(1)) is null && GilPayment.Of(Pay(840), FlowCause.NpcPurchase, Id(1)) is null, "The evidence of a repair is wrong.");
    }

    private static void Listing(Action<bool, string> check)
    {
        const ulong a = 0xa1, b = 0xb2;
        Dictionary<AssetKey, long> Market(params (AssetKey Asset, long Count)[] rows) => rows.ToDictionary(row => row.Asset, row => row.Count);
        MarketListingTracker Open(params (AssetKey, long)[] rows) { var t = new MarketListingTracker(Second); t.Observe(a, Market(rows), 0); return t; }
        CaptureEnvelope Bag(long before, long after, long ticks = 5000) => Quantity(1, ticks, null, null, (0, Potion, before, after));
        ImmutableArray<MarketListingChange> See(MarketListingTracker t, CaptureEnvelope q, long ticks, params (AssetKey, long)[] rows) { t.Observe(a, Market(rows), ticks); t.Changed(q); return t.Take(q.MonotonicTicks); }

        check(See(Open(), Bag(5, 4), 4990, (Potion, 1)) is [{ Before: 0, After: 1, Retainer: a } put] && put.Asset == Potion, "An item put up for sale was not seen.");
        check(See(Open((Potion, 1)), Bag(4, 5), 4990) is [{ Before: 1, After: 0 }], "An item taken off sale was not seen.");
        check(See(Open((Potion, 3), (Sword, 1)), Bag(5, 0), 4990, (Potion, 8), (Sword, 1)) is [{ Before: 3, After: 8 }], "A second stack of the same item was not seen.");
        var late = Open(); late.Changed(Bag(5, 4)); check(late.Take(5000).IsEmpty && late.Observe(a, Market((Potion, 1)), 5600) && late.Take(5600).Length == 1 && late.Take(5610).IsEmpty, "The list that changed a moment later was lost, or used twice.");
        // Only the list, only the own item, another count, item or direction.
        check(See(Open(), Quantity(1, 5000, (900, 800)), 4990, (Potion, 1)).IsEmpty && See(Open(), Bag(5, 4), 4990).IsEmpty, "One side alone became a listing.");
        check(See(Open(), Bag(5, 3), 4990, (Potion, 1)).IsEmpty && See(Open(), Bag(5, 4), 4990, (new(AssetNamespace.Item, Potion.Id), 1)).IsEmpty && See(Open(), Bag(4, 5), 4990, (Potion, 1)).IsEmpty, "Another count, quality or direction became a listing.");
        check(See(Open(), Bag(5, 4), 3400, (Potion, 1)).IsEmpty, "A list that changed long before became a listing.");
        check(See(Open(), Bag(5, 4), 4990, (Potion, 1), (Sword, 1)).IsEmpty, "A list that was loaded became a listing.");
        var other = Open(); other.Observe(b, Market((Potion, 1)), 4990); other.Changed(Bag(5, 4)); check(other.Take(5000).IsEmpty, "The list of another retainer became a listing.");
        var shut = Open(); shut.Observe(a, Market((Potion, 1)), 4900); shut.Observe(0, null, 4950); shut.Changed(Bag(5, 4)); check(shut.Take(5000).IsEmpty, "A listing counted without a proven retainer.");
        var loaded = new MarketListingTracker(Second); loaded.Observe(a, null, 0); loaded.Observe(a, Market((Potion, 1)), 4990); loaded.Changed(Bag(5, 4)); check(loaded.Take(5000).IsEmpty, "The first list became a listing.");
        check(See(Open(), Quantity(1, 5000, null, null, (0, Potion, 5, 0), (1, Potion, 0, 4)), 4990, (Potion, 1)).IsEmpty, "A stack that was also split became a listing.");
        check(See(Open(), Quantity(1, 5000, null, null, (3500, Sword, 1, 0)), 4990, (Sword, 1)) is [{ After: 1 }], "Gear from the armoury chest was not seen.");
        check(See(Open(), Quantity(1, 5000, null, null, (0, Potion, 3, 0), (1, Potion, 2, 0)), 4990, (Potion, 5)) is [var both] && both.Saved(Id(1)).Build(both.Quantity, new(Session.Id, CauseLogContracts.FlowSource, 1)) is { IsValid: true, Flows.Length: 2 } legs &&
            legs.Flows.All(leg => leg is { Kind: FlowKind.Transfer, IsOutflow: true, Cause: FlowCause.MarketListing }) && legs.Flows.Sum(leg => leg.Quantity) == 5, "Two bag places did not make one listing.");
        var baseline = Bag(5, 4); baseline = baseline with { Updates = [baseline.Updates[0] with { IsBaseline = true }] }; check(See(Open(), baseline, 4990, (Potion, 1)).IsEmpty, "The first read of the bags became a listing.");
    }

    private static void Matching(Action<bool, string> check)
    {
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope[] quantities, IReadEvidence[] evidence, params CauseLog[] logs)
        {
            var m = new CharacterCauseMatcher(Second); m.Begin(Session);
            foreach (var q in quantities) m.AddQuantity(q); foreach (var e in evidence) check(m.AddMove(e), "The matcher refused evidence."); foreach (var l in logs) m.AddLog(l);
            return m.Advance(quantities.Max(q => q.MonotonicTicks) + 2 * Second);
        }
        CauseLog Log(long sequence, uint id, AssetKey asset, long count, long gil = 0) => new(Id(sequence), Guid.NewGuid(), id, CauseActor.Unknown, asset, count, gil, At, 5000);
        var trip = Quantity(1, 5000, (9000, 8790), 132); var repair = Quantity(2, 5000, (9000, 8160)); var item = Quantity(3, 5000, null, null, (0, Potion, 5, 4));
        IReadEvidence teleport = GilPayment.Of(trip, FlowCause.Teleport, Id(1))!, paid = GilPayment.Of(repair, FlowCause.Repair, Id(2))!, listed = new MarketListingChange(item, 0xa1, Potion, 0, 1).Saved(Id(3));
        foreach (var (quantity, evidence, cause, kind, amount) in new[] { (trip, teleport, FlowCause.Teleport, FlowKind.Expenditure, 210L), (repair, paid, FlowCause.Repair, FlowKind.Expenditure, 840L), (item, listed, FlowCause.MarketListing, FlowKind.Transfer, 1L) })
        {
            check(Match([quantity], [evidence]) is [{ IsValid: true } result] && result.ContractVersion == evidence.Classification && result.Flows.Single() is { Confidence: Confidence.Estimated, IsOutflow: true } leg &&
                leg.Cause == cause && leg.Kind == kind && leg.Quantity == amount && leg.QuantityObservation == quantity.Id.ToString() && leg.CauseObservation == evidence.Id.ToString(), "The classification is wrong: " + cause);
            check(Match([quantity with { Id = quantity.Id with { Sequence = 99 } }], [evidence]).IsEmpty, "Evidence explained another record with the same numbers: " + cause);
            check(ReadEvidence.Read(evidence.Original(Session.Character)) is { } again && again.Equals(evidence), "The saved evidence cannot be read again: " + cause);
            var original = evidence.Original(Session.Character);
            foreach (var bad in new[] { original with { ObservedAt = At.AddDays(1) }, original with { MonotonicTicks = 1 }, original with { Evidence = "{}" }, original with { Evidence = "x" }, original with { Id = Id(77) }, original with { ContractVersion = "cause-log/v1" } })
                check(ReadEvidence.Read(bad) is null, "Changed evidence was read: " + cause);
        }
        check(teleport.Matches(trip) && !((GilPayment)teleport with { Territory = 130 }).Matches(trip), "A teleport to another place explained the arrival.");
        check(Match([repair], [paid, GilPayment.Of(repair, FlowCause.Repair, Id(4))!]).IsEmpty, "One payment took one of two explanations.");
        check(Match([item], [listed], Log(5, 720, Potion, 1)).IsEmpty, "A listing won against a message that the same item was discarded.");
        var mixed = Quantity(6, 5000, (9000, 8160), null, (0, Potion, 5, 4)); var first = GilPayment.Of(mixed, FlowCause.Repair, Id(6))!; var second = new MarketListingChange(mixed, 0xa1, Potion, 0, 1).Saved(Id(7));
        check(Match([mixed], [first, second]) is { Length: 2 } two && two.Select(value => value.Flows.Single().Cause).ToHashSet().SetEquals([FlowCause.Repair, FlowCause.MarketListing]), "Two explanations of different assets in one record were not both kept.");
        var spent = Quantity(8, 5000, (9000, 8160)); check(Match([spent], [GilPayment.Of(spent, FlowCause.Repair, Id(8))!], Log(9, 1258, Gil, 840)) is [{ ContractVersion: GilPayment.Version }], "A message about gil that came in hid gil that was paid.");
        foreach (var bad in new[] { (GilPayment)paid with { WalletAfter = 9000 }, (GilPayment)paid with { Cause = FlowCause.NpcPurchase }, (GilPayment)paid with { Territory = 5 }, (GilPayment)teleport with { Territory = 0 }, (GilPayment)paid with { Quantity = "" }, (GilPayment)paid with { WalletAfter = -1 }, (GilPayment)paid with { Receipt = Guid.Empty } })
            check(!bad.IsValid(), "A damaged payment is valid: " + bad);
        foreach (var bad in new[] { (MarketListing)listed with { ListedAfter = 0 }, (MarketListing)listed with { Retainer = 0 }, (MarketListing)listed with { Asset = Gil }, (MarketListing)listed with { ListedBefore = -1 }, (MarketListing)listed with { Receipt = Guid.Empty } })
            check(!bad.IsValid(), "A damaged listing is valid: " + bad);
    }
}
