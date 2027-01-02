using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

/// <summary>When a wallet change is a deposit or withdrawal, and when it stays unknown. Synthetic numbers only.</summary>
internal static class RetainerGilChecks
{
    // Only the last amount of the retainers is kept. What came after a point is taken off again.
    private static void Balances(Action<bool, string> check)
    {
        var day = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero); var gil = new AssetKey(AssetNamespace.Item, 1); long?[] own = [1000, 1000, 400, 400, 900, null, 950];
        // Day 2: 600 given. Day 3: a sale of 250. Day 4: 500 taken. Day 6: a sale of 70 that no list has shown yet.
        RetainerGilAfter[] after = [new(100, 320), new(100, 320), new(-500, 320), new(-500, 70), new(0, 70), new(0, 70), new(0, 0)];
        HistoricalBalancePage page = new(Guid.NewGuid(), Guid.NewGuid(), 9, gil, new("character", 7, 2000), new(day, day.AddDays(6)), StatisticsPeriod.Day, "UTC", "", day, day.AddDays(6),
            [.. own.Select((amount, i) => new HistoricalBalancePoint(day.AddDays(i), day.AddDays(i), amount, amount is null ? HistoricalBalanceStatus.Gap : HistoricalBalanceStatus.LastKnown, null, null, "Gil", true, false))], null) { WalletOnly = true, Trail = new([.. after], day.AddHours(30)) };
        long?[] Of(HistoricalBalancePage? p) => p is null ? [] : [.. p.Points.Select(point => point.Quantity)];
        // 5,000 were there at the end: 4,650 before everything, 5,250 after the deposit, 5,500 after the sale, and 5,000 after the withdrawal.
        check(Of(page.WithRetainers(5000, 70, day.AddDays(6))).SequenceEqual([null, null, 5650, 5900, 5900, null, 5950]), "The balance with the retainers is wrong: " + string.Join(",", Of(page.WithRetainers(5000, 70, day.AddDays(6)))));
        check(Of(page.WithRetainers(5000, 0, day.AddDays(6))).SequenceEqual([null, null, 5580, 5830, 5830, null, 5950]), "A sale that the list already shows counts like a new one.");
        check(Of(page.WithRetainers(100, 70, day.AddDays(6))) is [null, null, 750, 1000, 1000, null, 1050] && Of((page with { Trail = new([.. after], day) }).WithRetainers(200, 70, day.AddDays(6)))[1] is null, "A retainer had less than nothing.");
        check(Of((page with { Trail = new([.. after.Select(_ => default(RetainerGilAfter))], null) }).WithRetainers(5000, 0, day.AddDays(3))).SequenceEqual([null, null, null, null, 5900, null, 5950]), "Without a record the time before the first look is known.");
        check(page.WithRetainers(5000, 0, day.AddDays(6)) is { } whole && whole.Points.Select(p => p.AsOfUtc).SequenceEqual(page.Points.Select(p => p.AsOfUtc)) && whole.WalletHistory(3) == page.WalletHistory(3) && page.Points[^1].Quantity == 950, "The points moved, or the own balance changed.");
        check((page with { Trail = null }).WithRetainers(5000, 0, day) is null && (page with { WalletOnly = false }).WithRetainers(5000, 0, day) is null && (page with { Trail = new([.. after[1..]], null) }).WithRetainers(5000, 0, day) is null && (page with { Trail = new([.. after], day.AddDays(9)) }).WithRetainers(5000, 0, day.AddDays(8)) is null, "A balance without anything known about the retainers has them in it.");
    }

    public static void Run(Action<bool, string> check)
    {
        Balances(check);
        const ulong a = 0xa1, b = 0xb2; const long second = 1000; var at = new DateTimeOffset(2026, 12, 30, 11, 50, 0, TimeSpan.Zero);
        RetainerGilTracker Open(long wallet = 9000, long theirs = 500) { var t = new RetainerGilTracker(second); t.Observe(a, wallet, theirs, at, 0); return t; }
        RetainerGilChange? See(RetainerGilTracker t, ulong id, long wallet, long theirs, long ticks) => t.Observe(id, wallet, theirs, at.AddMilliseconds(ticks), ticks);

        // Both sides at once, and either side first.
        check(See(Open(), a, 8000, 1500, 16) == new RetainerGilChange(a, 9000, 8000, 500, 1500, at.AddMilliseconds(16), 16), "A deposit was not seen.");
        check(See(Open(), a, 9400, 100, 16) is { WalletBefore: 9000, WalletAfter: 9400 }, "A withdrawal was not seen.");
        foreach (var walletFirst in new[] { true, false })
        {
            var t = Open(); var half = walletFirst ? See(t, a, 8000, 500, 100) : See(t, a, 9000, 1500, 100);
            check(half is null && See(t, a, 8000, 1500, 900) is { WalletAfter: 8000, Ticks: 100 } && See(t, a, 8000, 1500, 950) is null, "Two sides that arrive apart were not one move: " + walletFirst);
        }
        // Not a move.
        var late = Open(); See(late, a, 8000, 500, 100); check(See(late, a, 8000, 500, 1200) is null && See(late, a, 8000, 1500, 1300) is null, "The other side came too late but still counted.");
        var lone = Open(); check(See(lone, a, 8000, 500, 100) is null && See(lone, a, 8000, 500, 2000) is null, "Gil that only left the wallet became a move.");
        check(See(Open(), a, 8000, 1499, 100) is null && See(Open(), a, 9000, 1500, 100) is null, "A different amount, or a sale of the retainer, became a move.");
        check(See(Open(), b, 8000, 1500, 100) is null && See(Open(), 0, 8000, 1500, 100) is null, "Another retainer, or none, made a move.");
        var shut = Open(); See(shut, 0, 0, 0, 50); check(See(shut, a, 8000, 1500, 100) is null, "A change while no retainer was proven became a move.");
        var back = Open(); See(back, a, 8000, 500, 100); See(back, a, 9000, 500, 200); check(See(back, a, 8000, 1500, 1900) is { Ticks: 1900 }, "A change that went back kept its old time.");
        var again = Open(); check(See(again, a, 8000, 1500, 100) is not null && See(again, a, 9000, 500, 400) is { WalletBefore: 8000, WalletAfter: 9000 } && See(again, a, 8000, 1500, 700) is not null, "Repeated moves were not separate.");

        // The saved wallet change must have the same two balances, near the same time, and only one explanation.
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 77)); var gil = new AssetKey(AssetNamespace.Item, 1); var wallet = new LedgerDomain("character", 77, 2000);
        CaptureEnvelope Quantity(long sequence, long before, long after, long ticks) => new(session.Character, new(session.Id, CharacterInventoryProjector.Source, sequence), at, ticks, "offline", "synthetic",
            [new(wallet, 1, false, true, [new(gil, "Gil", true, before, after)])], []);
        RetainerGilMove Move(long sequence, long before, long after, long ticks) => new(new(session.Id, CauseLogContracts.LogSource, sequence), Guid.NewGuid(), a, before, after, 50_000, 50_000 + before - after, at, ticks);
        CauseLog Log(long sequence, long amount, long ticks) => new(new(session.Id, CauseLogContracts.LogSource, sequence), Guid.NewGuid(), 1258, CauseActor.Unknown, gil, amount, 0, at, ticks);
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope[] quantities, RetainerGilMove[] moves, params CauseLog[] logs)
        {
            var m = new CharacterCauseMatcher(second); m.Begin(session);
            foreach (var q in quantities) m.AddQuantity(q); foreach (var v in moves) m.AddMove(v); foreach (var l in logs) m.AddLog(l);
            return m.Advance(quantities.Max(q => q.MonotonicTicks) + 2 * second);
        }
        foreach (var (before, after) in new[] { (9000L, 8000L), (8000L, 9000L), (0L, 5L), (5L, 0L) })
            check(Match([Quantity(1, before, after, 5000)], [Move(1, before, after, 4900)]) is [{ ContractVersion: RetainerGilMove.Version, IsValid: true } result] &&
                result.Flows.Single() is { Kind: FlowKind.Transfer, Cause: FlowCause.RetainerTransfer, Confidence: Confidence.Estimated } leg && leg.Quantity == Math.Abs(after - before) && leg.IsOutflow == after < before && leg.Domain == wallet,
                $"A wallet change was not classified as a move: {before}>{after}");
        check(Match([Quantity(1, 9000, 8000, 5000)], [Move(1, 9001, 8001, 5000)]).IsEmpty && Match([Quantity(1, 9000, 8000, 5000)], [Move(1, 8000, 9000, 5000)]).IsEmpty, "The same amount with other balances was accepted.");
        check(Match([Quantity(1, 9000, 8000, 5000)], [Move(1, 9000, 8000, 3999)]).IsEmpty, "A move at another time was accepted.");
        check(Match([Quantity(1, 9000, 8000, 5000)], [Move(1, 9000, 8000, 5000), Move(2, 9000, 8000, 5100)]).IsEmpty, "One wallet change took one of two moves.");
        check(Match([Quantity(1, 9000, 8000, 5000), Quantity(2, 9000, 8000, 5500)], [Move(1, 9000, 8000, 5200)]).IsEmpty, "One move explained one of two wallet changes.");
        check(Match([Quantity(1, 8000, 9000, 5000)], [Move(1, 8000, 9000, 5000)], Log(2, 1000, 5000)).IsEmpty, "A move won against a notification for the same gil.");
        check(Match([Quantity(1, 8000, 9000, 5000)], [Move(1, 8000, 9000, 5000)], Log(2, 40, 5000)) is [{ ContractVersion: RetainerGilMove.Version }], "A notification for another amount hid a proven move.");
        foreach (var (gap, count) in new[] { (600, 3), (450, 1) })
            check(Match([Quantity(1, 9000, 8000, 5000), Quantity(2, 8000, 9000, 5000 + gap), Quantity(3, 9000, 8000, 5000 + 2 * gap)],
                [Move(1, 9000, 8000, 5000), Move(2, 8000, 9000, 5000 + gap), Move(3, 9000, 8000, 5000 + 2 * gap)]).Length == count, "Balances that repeat within a second were guessed, or clear ones were lost: " + gap);

        var move = Move(1, 9000, 8000, 5000);
        check(RetainerGilMove.Read(move.Original(session.Character)) == move, "The saved evidence cannot be read again.");
        foreach (var bad in new[] { move with { RetainerAfter = 51_001 }, move with { WalletAfter = 9000, RetainerAfter = 50_000 }, move with { Retainer = 0 }, move with { WalletBefore = -1, WalletAfter = -1001 }, move with { Receipt = Guid.Empty }, move with { RetainerBefore = 1_000_000_000, RetainerAfter = 1_000_001_000 }, move with { Id = move.Id with { Source = "other" } } })
            check(!bad.IsValid() && RetainerGilMove.Read(bad.Original(session.Character)) is null, "Impossible evidence was accepted: " + bad);
        check(RetainerGilMove.Read(move.Original(session.Character) with { MonotonicTicks = 1 }) is null && RetainerGilMove.Read(move.Original(session.Character) with { Evidence = "{" }) is null, "Evidence that does not agree with its record was accepted.");
    }
}
