using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

/// <summary>What proves a market purchase or sale, and what stays unknown. Synthetic numbers only.</summary>
internal static class MarketChecks
{
    public static void Run(Action<bool, string> check)
    {
        const long second = 1000; var at = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 77)); var gil = new AssetKey(AssetNamespace.Item, 1); var potion = new AssetKey(AssetNamespace.Item, 4551);
        LedgerDomain Own(int container) => new("character", 77, container);

        // Purchases: the exact price in the wallet, with the item beside it or elsewhere.
        CaptureEnvelope Quantity(long sequence, long ticks, params (int Container, AssetKey Asset, long Before, long After)[] rows) => new(session.Character, new(session.Id, CharacterInventoryProjector.Source, sequence), at, ticks, "offline", "synthetic",
            [.. rows.GroupBy(r => r.Container).Select(g => new DomainUpdate(Own(g.Key), 1, false, true, [.. g.Select(r => new BalanceValue(r.Asset, "x", CauseLogContracts.IsCurrency(r.Asset), r.Before, r.After))]))], []);
        CauseLog Bought(uint id, AssetKey asset, long quantity, long price, long ticks, long sequence = 1) => new(new(session.Id, CauseLogContracts.LogSource, sequence), Guid.NewGuid(), id, CauseActor.Unknown, asset, quantity, price, at, ticks);
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope[] quantities, params CauseLog[] logs)
        {
            var m = new CharacterCauseMatcher(second); m.Begin(session); foreach (var q in quantities) m.AddQuantity(q);
            foreach (var l in logs) check(m.AddLog(l), "A purchase notification was refused.");
            return m.Advance(quantities.Max(q => q.MonotonicTicks) + 2 * second);
        }
        var paid = (2000, gil, 9000L, 6900L); var three = Bought(734, potion, 3, 2100, 5000); var single = Bought(735, potion, 1, 2100, 5000);
        check(Match([Quantity(1, 5000, paid, (0, potion, 4, 7))], three) is [{ Flows.Length: 2 } both] && both.Flows.All(f => f.Cause == FlowCause.MarketPurchase && f.Confidence == Confidence.Estimated) &&
            both.Flows.Single(f => f.Asset == gil) is { IsOutflow: true, Quantity: 2100, Kind: FlowKind.Expenditure } && both.Flows.Single(f => f.Asset == potion) is { IsOutflow: false, Quantity: 3 }, "A purchase was not recognised.");
        check(Match([Quantity(1, 5000, paid)], single) is [{ Flows.Length: 1 } alone] && alone.Flows[0].Asset == gil, "A purchase that went to the armoury was not recognised.");
        check(Match([Quantity(1, 5000, paid), Quantity(2, 5400, (0, potion, 0, 1))], single) is [{ Flows.Length: 1 }], "An item that arrived later hid the purchase.");
        check(Match([Quantity(1, 5000, (2000, gil, 9000, 6901))], single).IsEmpty && Match([Quantity(1, 5000, (2000, gil, 6900, 9000))], single).IsEmpty, "Another price, or gil that came in, became a purchase.");
        check(Match([Quantity(1, 5000, paid, (0, potion, 4, 6))], three).IsEmpty && Match([Quantity(1, 5000, paid, (0, potion, 7, 4))], three).IsEmpty, "Another number of items became a purchase.");
        check(Match([Quantity(1, 5000, paid)], single, single with { Id = single.Id with { Sequence = 2 }, Receipt = Guid.NewGuid() }).IsEmpty && Match([Quantity(1, 5000, paid)], single with { MonotonicTicks = 3900 }).IsEmpty, "A second notification, or an old one, was guessed.");
        check(!CauseLogContracts.IsValid(single with { Gil = 0 }) && !CauseLogContracts.IsValid(single with { Quantity = 2 }) && !CauseLogContracts.IsValid(Bought(1687, potion, 1, 50, 5000) with { LogId = MarketSales.One }), "A purchase without a price, or a sale as a wallet notification, is valid.");
        check(Match([Quantity(1, 5000, (2000, gil, 9000, 6900))], Bought(1687, potion, 1, 2100, 5000)).IsEmpty, "A shop purchase without its item is accepted now.");

        // Sales: the saved evidence gives exactly its flows.
        var sale = new MarketSale(MarketSales.Several, 3, potion, 5, 1000, 4750); var id = new ObservationId(session.Id, MarketSales.Source, 1); var saved = MarketSales.Build(sale, session.Character, id, at, 5000);
        check(saved.IsValid && MarketSales.Proven(saved) && MarketSales.ReadSale(saved) == sale && MarketSales.ReadAbsence(saved) is null && saved.Flows[0] is { Quantity: 4750, IsCurrency: true, IsOutflow: false, Confidence: Confidence.Estimated, Kind: FlowKind.Acquisition } leg &&
            leg.Domain == MarketSales.Place(session.Character) && leg.Domain != Own(2000) && saved.Flows[1] is { Quantity: 5, IsOutflow: true }, "A sale is not saved as its evidence says.");
        var absence = new MarketAbsence(900, 2, at); var away = MarketSales.Build(absence, session.Character, id with { Sequence = 2 }, at, 5000);
        check(away.IsValid && MarketSales.Proven(away) && MarketSales.ReadAbsence(away) == absence && away.Flows.Single() is { Quantity: 900, Cause: FlowCause.MarketSaleAway }, "A sale while away is not saved as its evidence says.");
        foreach (var bad in new[] { sale with { Received = 0 }, sale with { Received = 5001 }, sale with { Quantity = 0 }, sale with { LogId = 734 }, sale with { LogId = MarketSales.One }, sale with { Asset = gil }, sale with { Listed = 0 } }) check(!bad.IsValid(), "An impossible sale is valid: " + bad);
        check(!MarketSales.Proven(saved with { Flows = [saved.Flows[0] with { Quantity = 4751 }, saved.Flows[1]] }) && !MarketSales.Proven(saved with { Flows = [saved.Flows[0]] }) && !MarketSales.Proven(saved with { ContractVersion = MarketSales.AbsenceVersion }) &&
            !MarketSales.Proven(saved with { Evidence = "{" }) && !MarketSales.Proven(saved with { Evidence = "null" }) && !MarketSales.Proven(saved with { Id = id with { Source = "other" } }), "Changed evidence or flows are still proven.");

        // Sales that no notification told about.
        RetainerListEntry Row(ulong retainer, long amount, int selling, bool known = true) => new(retainer, "R", amount, known, selling);
        var start = RetainerSales.Empty.Observe([Row(1, 1000, 5), Row(2, 400, 3)], at).Next;
        check(start.IsValid && RetainerSales.Empty.Observe([Row(1, 1000, 5)], at).Sale is null && ReferenceEquals(start.Observe([Row(1, 1000, 5), Row(2, 400, 3)], at.AddHours(1)).Next, start), "The first list, or an unchanged one, was a sale.");
        var later = at.AddHours(2);
        check(start.Observe([Row(1, 1900, 3), Row(2, 400, 3)], later) is { Sale: { Received: 900, Sold: 2 } found } && found.Since == at, "A sale while away was not found.");
        check(start.Observe([Row(1, 1900, 5), Row(2, 400, 3)], later).Sale is null && start.Observe([Row(1, 1000, 3), Row(2, 400, 3)], later).Sale is null && start.Observe([Row(1, 1900, 6), Row(2, 100, 2)], later).Sale is null, "More gil alone, or a listing that ended alone, was a sale.");
        check(start.Observe([Row(1, 1900, 4), Row(2, 900, 3)], later).Sale is { Received: 900, Sold: 1 }, "More gil of a retainer that sold nothing was added to a sale.");
        check(start.Observe([Row(1, 5000, 1, false), Row(2, 400, 3)], later) is { Sale: null } half && ReferenceEquals(half.Next, start), "A retainer that was not read was a sale.");
        var moved = start.Move(1, 500); check(moved.Observe([Row(1, 1500, 4), Row(2, 400, 3)], later).Sale is null && moved.Observe([Row(1, 2400, 4), Row(2, 400, 3)], later).Sale is { Received: 900, Sold: 1 }, "Gil that the character gave was counted as a sale.");
        check(start.Move(1, -300).Observe([Row(1, 1600, 4), Row(2, 400, 3)], later).Sale is { Received: 900 }, "Gil that the character took hid a part of a sale.");
        check(moved.Observe([Row(1, 1500, 5), Row(2, 400, 3)], later).Next.Observe([Row(1, 1700, 4), Row(2, 400, 3)], later).Sale is { Received: 200 }, "A deposit was taken off twice.");
        var told = start.Told(900); check(told.Observe([Row(1, 1900, 4), Row(2, 400, 3)], later) is { Sale: null, Next: { Notified: 0, Notifications: 0 } }, "A notified sale counts a second time.");
        check(told.Observe([Row(1, 1900, 4), Row(2, 900, 2)], later).Sale is { Received: 500, Sold: 1 }, "A notified sale hid another one.");
        check(told.Observe([Row(1, 1000, 5), Row(2, 500, 3)], later).Next is { Notified: 800, Notifications: 1 } && told.IsValid && start.Told(0) == start, "Notified gil that was not seen yet was forgotten.");

        // Through the tracker: two equal lists, and a sale is reported once.
        var tracker = new RetainerBookTracker(); void See(long amount, int selling) => tracker.Observe(new([Row(1, amount, selling)], null), at);
        See(1000, 5); See(1000, 5); See(1900, 4); check(tracker.Sale is null, "One read was enough for a sale."); See(1900, 4); check(tracker.Sale is { Received: 900 }, "The tracker reports no sale."); See(1900, 4); check(tracker.Sale is null && tracker.Book is { IsValid: true, Gil: 1900 }, "A sale was reported twice.");
    }
}
