using System.Collections.Immutable;
using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

/// <summary>Gil given to a retainer and taken back, through the real pipeline, writer and readers. Synthetic values in an artifact ledger.</summary>
internal static class RetainerMoveScenarios
{
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "retainer-moves", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder); var path = Path.Combine(folder, "ledger.db");
        await BesideBonusAsync(Path.Combine(folder, "beside", "ledger.db"), check);
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9951)); var wallet = new LedgerDomain("character", 9951, 2000);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-10); long balance = 100_000, theirs = 5_000, quantities = 0, evidence = 0, flows = 1000;
        long Mono(int s) => (1000L + s) * frequency;
        CaptureEnvelope Quantity(int s, long change)
        {
            var before = balance; balance += change; var first = ++quantities == 1;
            return new(session.Character, new(session.Id, CharacterInventoryProjector.Source, quantities), start.AddSeconds(s), Mono(s), "offline-move/v1", "synthetic wallet",
                [new(wallet, 1, first, true, [new(Gil, "Gil", true, first ? null : before, balance)])],
                first ? [] : [new(wallet, Gil, "Gil", true, FlowKind.Unknown, Math.Abs(change), Confidence.Unclassified, true, "synthetic unknown", change < 0)]);
        }
        RetainerGilMove Move(int s, long change)
        { var before = theirs; theirs -= change; return new(new(session.Id, CauseLogContracts.LogSource, ++evidence), Guid.NewGuid(), 0xa1, balance - change, balance, before, theirs, start.AddSeconds(s), Mono(s)); }

        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character))
        {
            void Save(CaptureEnvelope value) => check(writer.TryEnqueue(value) == AdmissionResult.Accepted, "A synthetic record was refused.");
            long clock = 0; var made = new List<CaptureEnvelope>();
            await using (var pipeline = new CharacterCausePipeline(value => { lock (made) made.Add(value); return writer.TryEnqueue(value); }, clock: () => Volatile.Read(ref clock)))
            {
                pipeline.Begin(session); Save(Quantity(0, 0));
                // As in the user's list: given, taken, given. Then gil that is really unknown, and gil that the game explained.
                foreach (var (s, change, moved) in new[] { (10, 1000L, true), (20, -1000L, true), (30, 1000L, true), (40, -2500L, false) })
                {
                    var quantity = Quantity(s, change); Save(quantity); pipeline.AddQuantity(quantity);
                    if (!moved) continue;
                    var move = Move(s, change); Save(move.Original(session.Character)); check(pipeline.AddMove(move), "The pipeline refused a move.");
                }
                var paid = Quantity(50, 700); Save(paid); pipeline.AddQuantity(paid);
                var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++evidence), Guid.NewGuid(), 1258, CauseActor.Unknown, Gil, 700, 0, start.AddSeconds(50), Mono(50));
                Save(new(session.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(log), [], [])); pipeline.AddLog(log);
                var wait = Stopwatch.StartNew(); Volatile.Write(ref clock, Mono(52));
                while (wait.Elapsed < TimeSpan.FromSeconds(20)) { lock (made) if (made.Count >= 4) break; await Task.Delay(20); }
            }
            await writer.FlushAsync(); check(made.Count == 4 && made.Count(value => value.ContractVersion == RetainerGilMove.Version) == 3, "The pipeline did not find three moves and one source: " + made.Count);

            var reader = new LedgerReader(path, session.Character, LedgerPurpose.Character); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(5));
            var money = await reader.MoneyFlowAsync(range);
            check(money is { UnresolvedIn: 0, UnresolvedOut: 2500, MovedIn: 2000, MovedOut: 1000, ObservedNet: -800 } && money.Income(true) == 700 && money.Expense(true) == 0 && money.Sources.Single().Cause == FlowCause.GilObtained,
                $"Moves are still unknown, or became income: {money}");
            check(money.UnexplainedNet(true) == -2500, "The difference still counts moves: " + money.UnexplainedNet(true));
            var trend = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
            check(trend.Points.Sum(p => p.MovedIn) == 2000 && trend.Points.Sum(p => p.MovedOut) == 1000 && trend.Points.Sum(p => p.UnresolvedIn) == 0 && trend.Points.Sum(p => p.UnresolvedOut) == 2500 &&
                trend.Points.Sum(p => p.Amounts.Income(true)) == 700 && trend.Points.Sum(p => p.Difference(true) ?? 0) == -2500 && trend.Sources.Single().Cause == FlowCause.GilObtained, "The chart has other totals than the summary.");

            var all = await reader.ActivitiesAsync(new(range)); var rows = all.Items.Where(row => row.Cause == FlowCause.RetainerTransfer).ToArray();
            check(all.Items.Length == 6 && rows.Length == 3 && rows.All(row => row is { FlowKind: FlowKind.Transfer, Confidence: Confidence.Estimated, HasGap: false, HasAdditionalChanges: false, EvidenceCount: 3 }) &&
                rows.Select(row => row.Amounts.Single().Change).SequenceEqual([1000L, -1000L, 1000L]), "A move is not one row with its evidence: " + string.Join(" | ", all.Items));
            var unknown = await reader.ActivitiesAsync(money.UnresolvedHistory()); check(unknown.Items.Length == 1 && unknown.Items[0].UnresolvedAmount is { Decrease: 2500 }, "The list of unknown gil still has moves.");
            var chosen = await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = FlowCause.RetainerTransfer }); check(chosen.Items.Length == 3, "Moves cannot be chosen by their source.");
            foreach (var income in new[] { true, false }) check((await reader.ActivitiesAsync(money.History(income))).Items.Length == (income ? 1 : 0), "A move is in the income or expense list.");

            var detail = await reader.ActivityDetailAsync(rows[0].RootCommit, all.Fence, all.Dataset, all.Revision);
            check(detail.Records.Length == 3 && detail.Records.Single(r => r.RecordedGilMove is not null).RecordedGilMove is { Retainer: 0xa1, RetainerBefore: 5000, RetainerAfter: 4000 } &&
                detail.Records.All(r => r.SavedCauses.Length == 1 && r.SavedCauses[0].Logs.Length == 1), "The evidence of a move cannot be read back.");
            var near = await reader.CauseLogWindowAsync(rows[0].RootCommit, all.Fence, all.Dataset, all.Revision); check(near is { Logs.IsEmpty: true }, "A move is listed as a damaged game notification.");

            // Forged or repeated classifications never count.
            var parent = Quantity(60, -300); Save(parent); var used = Move(60, -300); Save(used.Original(session.Character)); var good = used.Build(parent, new(session.Id, CauseLogContracts.FlowSource, ++flows)); var leg = good.Flows[0];
            var other = Quantity(61, -300); Save(other); var absent = new RetainerGilMove(new(session.Id, CauseLogContracts.LogSource, 900), Guid.NewGuid(), 0xa1, other.Updates[0].Values[0].Before!.Value, balance, 9000, 9300, other.ObservedAt, other.MonotonicTicks);
            CaptureEnvelope With(FlowLeg changed) => good with { Id = good.Id with { Sequence = ++flows }, Flows = [changed] };
            var forged = new (string Name, CaptureEnvelope Value)[]
            {
                ("evidence never saved", absent.Build(other, new(session.Id, CauseLogContracts.FlowSource, ++flows))), ("other wallet change", good with { Id = good.Id with { Sequence = ++flows }, ObservedAt = other.ObservedAt, MonotonicTicks = other.MonotonicTicks, Flows = [leg with { QuantityObservation = other.Id.ToString() }] }),
                ("other amount", With(leg with { Quantity = 299 })), ("other direction", With(leg with { IsOutflow = false })), ("as expense", With(leg with { Kind = FlowKind.Expenditure })), ("confirmed", With(leg with { Confidence = Confidence.Confirmed })),
                ("other source", With(leg with { Cause = FlowCause.NpcPurchase })), ("other receipt", With(leg with { ReceiptId = Guid.NewGuid() })), ("twice in one", good with { Id = good.Id with { Sequence = ++flows }, Flows = [leg, leg with { ReceiptLeg = 1 }] }),
            };
            foreach (var (_, value) in forged) Save(value);
            Save(good); Save(good with { Id = good.Id with { Sequence = ++flows } }); await writer.FlushAsync();
            var after = await reader.MoneyFlowAsync(range);
            check(after is { MovedIn: 2000, MovedOut: 1300, UnresolvedOut: 2800 } && after.Expense(true) == 0, $"A forged or repeated move counted: {after}");
            foreach (var (name, value) in forged) check(Verified(path, value) == 0, "A forged classification was accepted: " + name);
            check(Verified(path, good) == 1, "The honest classification was refused.");
        }
    }

    /// <summary>A duty reward with two notifications is proven again from the saved records around it. A deposit just before must not stop that.</summary>
    private static async Task BesideBonusAsync(string path, Action<bool, string> check)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9952)); var wallet = new LedgerDomain("character", 9952, 2000);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-5); long Mono(double s) => (long)((1000 + s) * frequency); var made = new List<CaptureEnvelope>();
        CaptureEnvelope Quantity(long sequence, double s, long? before, long after) => new(session.Character, new(session.Id, CharacterInventoryProjector.Source, sequence), start.AddSeconds(s), Mono(s), "offline-move/v1", "synthetic wallet",
            [new(wallet, 1, before is null, true, [new(Gil, "Gil", true, before, after)])], before is null ? [] : [new(wallet, Gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - before.Value), Confidence.Unclassified, true, "synthetic unknown", after < before)]);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character); var matcher = new CharacterCauseMatcher(frequency); matcher.Begin(session);
        void Save(CaptureEnvelope value) => check(writer.TryEnqueue(value) == AdmissionResult.Accepted, "A synthetic record was refused.");
        Save(Quantity(1, 0, null, 9000)); var given = Quantity(2, 10, 9000, 8000); var reward = Quantity(3, 11.5, 8000, 20_500); Save(given); Save(reward); matcher.AddQuantity(given); matcher.AddQuantity(reward);
        var move = new RetainerGilMove(new(session.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 0xa1, 9000, 8000, 0, 1000, given.ObservedAt, given.MonotonicTicks); Save(move.Original(session.Character)); matcher.AddMove(move);
        foreach (var (id, amount, n) in new[] { (2246u, 12_000L, 2L), (1258u, 500L, 3L) })
        {
            var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, n), Guid.NewGuid(), id, CauseActor.Local, Gil, amount, 0, reward.ObservedAt, reward.MonotonicTicks);
            Save(new(session.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(log), [], [])); matcher.AddLog(log);
        }
        made.AddRange(matcher.Advance(Mono(14))); foreach (var value in made) Save(value); await writer.FlushAsync();
        check(made.Count == 2 && made.All(value => Verified(path, value) == value.Flows.Length), "A deposit beside a duty reward was refused, or refused the reward: " + string.Join(", ", made.Select(value => value.ContractVersion + "=" + Verified(path, value))));
        // The same reward before its deposit is classified: the saved evidence is still open and is read again.
        var second = Path.Combine(Path.GetDirectoryName(path)!, "open", "ledger.db"); Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        await using var late = await LedgerWorkspace.OpenAsync(second, session, LedgerPurpose.Character);
        foreach (var row in await Payloads(path)) if (row.Id.Source != CauseLogContracts.FlowSource) check(late.TryEnqueue(row) == AdmissionResult.Accepted, "A copied record was refused.");
        var set = made.Single(value => MoneyBonusSet.IsSet(value.ContractVersion)); late.TryEnqueue(set); await late.FlushAsync(); check(Verified(second, set) == 2, "Open evidence of a deposit refused a duty reward.");
    }

    private static Task<List<CaptureEnvelope>> Payloads(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT payload FROM Observations WHERE payload IS NOT NULL ORDER BY commit_id"; using var rows = cmd.ExecuteReader(); var result = new List<CaptureEnvelope>();
        while (rows.Read()) result.Add(System.Text.Json.JsonSerializer.Deserialize<CaptureEnvelope>(rows.GetString(0))!); return Task.FromResult(result);
    }

    private static long Verified(string path, CaptureEnvelope value)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT coalesce(sum(f.verified),0) FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id WHERE o.stable_id=$id"; cmd.Parameters.AddWithValue("$id", value.Id.ToString()); return (long)cmd.ExecuteScalar()!;
    }
}
