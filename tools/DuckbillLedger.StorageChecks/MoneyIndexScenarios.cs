using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

// The optional money index may only change how long a total takes. A ledger large enough to
// be read by time is compared with sums made here, with the index and without it.
internal static class MoneyIndexScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9953);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var path = Path.Combine(root, "money-index", "ledger.db");
        FlowCause[] income = [FlowCause.NpcSale, FlowCause.RouletteBonus, FlowCause.Unspecified];
        var count = LedgerReader.FilterCandidateLimit + 1200; long seq = 0, gilNow = 1_000_000; var queued = 0;
        var legs = new List<(DateTimeOffset At, FlowCause? Cause, FlowKind Kind, Confidence Confidence, long Quantity, bool Out)>();
        var nets = new List<(DateTimeOffset At, long Net)>(); var unproven = new List<DateTimeOffset>();
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            async Task Add(CaptureEnvelope value)
            {
                if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Money index fixture admission failed.");
                if (++queued % 200 == 0) await writer.FlushAsync(); // A full queue would be saved as a real gap.
            }
            await Add(new(character, new(session.Id, CharacterInventoryProjector.Source, ++seq), start.AddTicks(-1), seq, "offline", "synthetic start",
                [new(wallet, 1, true, true, [new(gil, "Gil", true, null, gilNow)])], []));
            for (var i = 0; i < count; i++)
            {
                var at = start.AddMinutes(i * 60);
                // Several sources in one record. The second and third are not in the index.
                var flows = Enumerable.Range(0, 1 + i % 3).Select(n =>
                {
                    var cause = income[(i + n) % income.Length]; var sure = (i + n) % 4 == 0 ? Confidence.Estimated : Confidence.Confirmed;
                    var spent = i % 5 == 0; if (spent) cause = FlowCause.NpcPurchase;
                    var kind = spent ? FlowKind.Expenditure : FlowKind.Acquisition; var amount = 7L + i % 90 + n * 1000;
                    legs.Add((at, cause, kind, sure, amount, spent));
                    return new FlowLeg(wallet, gil, "Gil", true, kind, amount, sure, true, "synthetic", IsOutflow: spent, Cause: cause);
                }).ToArray();
                await Add(new(character, new(session.Id, "money-index", ++seq), at, seq, "offline", "synthetic sources", [], [.. flows]));
                if (i % 2 != 0) { var change = i % 7 - 3; if (change == 0) change = 9; var next = gilNow + change;
                    legs.Add((at, null, FlowKind.Unknown, Confidence.Unclassified, Math.Abs(change), change < 0)); nets.Add((at, change));
                    await Add(new(character, new(session.Id, CharacterInventoryProjector.Source, ++seq), at, seq, "offline", "synthetic change",
                        [new(wallet, 1, false, true, [new(gil, "Gil", true, gilNow, next)])],
                        [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(change), Confidence.Unclassified, true, "synthetic unknown", IsOutflow: change < 0)]));
                    gilNow = next; }
            }
            await writer.FlushAsync();
        }
        // One original without a readable unit stays unproven, not assumed to be gil.
        using (var db = SqliteRuntime.Open(path, false))
        {
            var commit = SqliteRuntime.Long(db, "SELECT max(commit_id) FROM QuantityChanges");
            var at = new DateTimeOffset(SqliteRuntime.Long(db, "SELECT observed FROM Observations WHERE commit_id=$c", ("$c", commit)), TimeSpan.Zero);
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].Values[0].IsCurrency') WHERE commit_id=$c", ("$c", commit));
            unproven.Add(at); nets.RemoveAll(n => n.At == at);
        }
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        long Indexes() { using var db = SqliteRuntime.Open(path, true); return SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE type='index' AND name='ix_money'"); }
        string Plan()
        {
            using var db = SqliteRuntime.Open(path, true);
            return LedgerReader.CalendarLegs(db, false, null, wallet.ToString(), long.MaxValue, money: true);
        }
        long Originals()
        {
            using var db = SqliteRuntime.Open(path, true);
            return SqliteRuntime.Long(db, "SELECT count(*)*1000003+sum(length(payload)) FROM Observations");
        }
        HistoryRange[] ranges = [new(start, start.AddDays(400)), new(start.AddDays(3).AddMinutes(1), start.AddDays(150)), new(start.AddDays(60), start.AddDays(61))];
        async Task<List<string>> Read(string label)
        {
            var texts = new List<string>();
            foreach (var range in ranges)
            {
                var inside = legs.Where(l => l.At >= range.FromUtc && l.At < range.ToUtc).ToArray();
                long Sum(IEnumerable<(DateTimeOffset At, FlowCause? Cause, FlowKind Kind, Confidence Confidence, long Quantity, bool Out)> rows, Confidence sure, FlowKind kind) =>
                    rows.Where(l => l.Confidence == sure && l.Kind == kind).Sum(l => l.Quantity);
                var flow = await reader.MoneyFlowAsync(range);
                var expected = inside.Where(l => l.Cause is not null).GroupBy(l => l.Cause!.Value).OrderBy(g => (int)g.Key).Select(g => new MoneySourceRow(g.Key,
                    Sum(g, Confidence.Confirmed, FlowKind.Acquisition), Sum(g, Confidence.Confirmed, FlowKind.Expenditure),
                    Sum(g, Confidence.Estimated, FlowKind.Acquisition), Sum(g, Confidence.Estimated, FlowKind.Expenditure)));
                check(flow.Sources.SequenceEqual(expected), $"Money index {label}: sources differ from the independent sums.");
                var unknown = inside.Where(l => l.Cause is null).ToArray();
                check(flow.UnresolvedIn == unknown.Where(l => !l.Out).Sum(l => l.Quantity) && flow.UnresolvedOut == unknown.Where(l => l.Out).Sum(l => l.Quantity),
                    $"Money index {label}: unknown amounts differ.");
                var net = nets.Where(n => n.At >= range.FromUtc && n.At < range.ToUtc).ToArray();
                check(flow.ObservedNet == (net.Length == 0 ? null : net.Sum(n => n.Net)) &&
                    flow.UnprovenQuantityValues == unproven.Count(a => a >= range.FromUtc && a < range.ToUtc), $"Money index {label}: wallet change differs.");
                var trend = await reader.MoneyTrendAsync(range, StatisticsPeriod.Month, TimeZoneInfo.Utc);
                check(trend.Points.All(p => p.Amounts.ConfirmedIncome == Sum(inside.Where(l => l.At >= p.FromUtc && l.At < p.ToUtc), Confidence.Confirmed, FlowKind.Acquisition)) &&
                    trend.Points.Sum(p => p.UnresolvedOut) == flow.UnresolvedOut && trend.Points.Sum(p => p.ObservedNet ?? 0) == (flow.ObservedNet ?? 0) &&
                    trend.Sources.GroupBy(s => s.Cause).All(g => g.Sum(s => s.Amounts.Income(true)) == expected.Single(e => e.Cause == g.Key) switch { var e => e.ConfirmedIncome + e.EstimatedIncome }),
                    $"Money index {label}: chart differs from the summary.");
                texts.Add(string.Join("|", flow.Sources) + "/" + string.Join("|", trend.Points) + "/" + string.Join("|", trend.Sources));
            }
            return texts;
        }
        check(Indexes() == 1 && Plan().Contains("ix_money", StringComparison.Ordinal), "A new ledger does not use the money index.");
        var with = await Read("present"); var before = Originals();
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "DROP INDEX ix_money");
        check(Plan().Contains("ix_observed", StringComparison.Ordinal), "A ledger without the index has no fallback.");
        check(with.SequenceEqual(await Read("missing")), "Money index changed a result.");
        check(Indexes() == 0, "Reading a ledger created the money index.");
        await using (await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), character), LedgerPurpose.Offline)) { }
        check(Indexes() == 1 && Originals() == before, "Opening an older ledger did not add the index, or changed an original.");
        check(with.SequenceEqual(await Read("added")), "The added index changed a result.");

        // A damaged original must not stop recording.
        using (var db = SqliteRuntime.Open(path, false))
            SqliteRuntime.Execute(db, "DROP INDEX ix_money; UPDATE Observations SET payload='not json' WHERE commit_id=2;");
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), character), LedgerPurpose.Offline))
            await writer.FlushAsync();
        using (var db = SqliteRuntime.Open(path, true))
            check(Indexes() == 0 && SqliteRuntime.String(db, "SELECT payload FROM Observations WHERE commit_id=2") == "not json",
                "A damaged original was changed, or the ledger was not opened as before.");
    }
}
