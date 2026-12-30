using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static partial class MoneyBonusSetScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9965);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Tome = new(AssetNamespace.Item, 517);
    private static readonly LedgerDomain Wallet = new("character", Character.ContentId, 2000), Bag = new("character", Character.ContentId, 2);
    private const long Mono = 3431233484833;
    private static readonly long Frequency = Stopwatch.Frequency;
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-5);
    private static DateTimeOffset Time(long mono) => At.AddTicks((long)((mono - Mono) / (double)Frequency * TimeSpan.TicksPerSecond));
    private static CaptureEnvelope Q(LedgerSession session, long amount = 16320, long sequence = 2, long? mono = null, long before = 99939, bool extra = true)
    {
        var updates = ImmutableArray.CreateBuilder<DomainUpdate>();
        updates.Add(new(Wallet, 1, false, true, [new(Gil, "Gil", true, before, before + amount)]));
        if (extra) updates.Add(new(Bag, 1, false, true, [new(Tome, "Synthetic physical reward", false, 58, 60)]));
        return new(Character, new(session.Id, CharacterInventoryProjector.Source, sequence), Time(mono ?? Mono), mono ?? Mono,
            "character-current-view/v1", "Synthetic numeric reproduction; not user DB", updates.ToImmutable(),
            [new(Wallet, Gil, "Gil", true, FlowKind.Unknown, Math.Abs(amount), Confidence.Unclassified, true, "Synthetic unresolved quantity", amount < 0)]);
    }
    private static CauseLog L(LedgerSession session, uint id = 2246, long amount = 12000, long sequence = 1, long? mono = null) =>
        new(new(session.Id, CauseLogContracts.LogSource, sequence), Guid.NewGuid(), id, CauseActor.Local, Gil, amount, 0,
            Time(mono ?? Mono - 305244), mono ?? Mono - 305244);
    private static CauseLog[] Logs(LedgerSession session) => [L(session), L(session, 2244, 4320, 2, Mono - 54234)];
    private static CaptureEnvelope Raw(CauseLog log) => new(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
    private static CaptureEnvelope Build(CaptureEnvelope q, CauseLog[] logs, long sequence = 1) => MoneyBonusSet.Build(q, logs, new(q.Id.Session, CauseLogContracts.FlowSource, sequence));
    private static CharacterCauseMatcher Matcher(LedgerSession session) { var matcher = new CharacterCauseMatcher(Frequency); matcher.Begin(session); return matcher; }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var q = Q(session); var logs = Logs(session);
        check(MoneyBonusSet.Matches(q, logs), "Complete two Local bonus originals did not cover the wallet delta.");
        var interpretation = Build(q, logs);
        check(interpretation.IsValid && interpretation.ContractVersion == MoneyBonusSet.Version && interpretation.Flows.Length == 2 &&
            interpretation.Flows.Sum(flow => flow.Quantity) == 16320 && interpretation.Flows.All(flow => flow.Confidence == Confidence.Estimated),
            "Bonus allocation changed quantities or promoted estimates to confirmed receipts.");
        check(interpretation.Flows.All(flow => flow.QuantityObservation == q.Id.ToString()) &&
            interpretation.Flows.Select(flow => flow.CauseObservation).ToHashSet().SetEquals(logs.Select(log => log.Id.ToString())) &&
            interpretation.Flows.All(flow => flow.ReceiptLeg == 0) && interpretation.Updates.IsEmpty,
            "Bonus set lost independent original references or reapplied quantities.");
        var triples = logs.Append(L(session, 2163, 500, 3, Mono - 1)).ToArray();
        check(MoneyBonusSet.Matches(Q(session, 16820), triples) && Build(Q(session, 16820), triples).Flows.Length == 3,
            "Three distinct Local bonus types could not allocate a complete wallet change.");
        var invalidLogs = new (string Name, CauseLog[] Logs)[]
        {
            ("single", [logs[0]]), ("missing", []), ("too-many", [.. triples, L(session, 1258, 1, 4), L(session, 1258, 1, 5)]),
            ("unknown-actor", [logs[0], logs[1] with { Actor = CauseActor.Unknown }]),
            ("other-actor", [logs[0], logs[1] with { Actor = CauseActor.Other }]),
            ("wrong-sum", [logs[0], logs[1] with { Quantity = 4321 }]),
            ("duplicate-type", [logs[0], logs[1] with { LogId = 2246 }]),
            ("duplicate-id", [logs[0], logs[1] with { Id = logs[0].Id }]),
            ("duplicate-receipt", [logs[0], logs[1] with { Receipt = logs[0].Receipt }]),
            ("foreign-session", [logs[0], logs[1] with { Id = logs[1].Id with { Session = Guid.NewGuid() } }]),
            ("generic-other", [logs[0], logs[1] with { LogId = 1258, Actor = CauseActor.Other }]),
            ("generic-sum", [logs[0], logs[1], logs[1] with { LogId = 1258, Id = logs[1].Id with { Sequence = 9 }, Receipt = Guid.NewGuid() }]),
            ("wrong-unit", [logs[0], logs[1] with { Asset = Tome }]),
            ("hq-gil", [logs[0], logs[1] with { Asset = new(AssetNamespace.Item, 1, isHq: true) }]),
            ("extra-gil-field", [logs[0], logs[1] with { Gil = 1 }]),
            ("overflow-notification", [logs[0], logs[1] with { Quantity = long.MaxValue }]),
        };
        foreach (var (name, values) in invalidLogs) check(!MoneyBonusSet.Matches(q, values), "Bonus-set numeric guard failed: " + name);
        var badQuantities = new (string Name, CaptureEnvelope Quantity)[]
        {
            ("wrong-source", q with { Id = q.Id with { Source = CharacterArmouryProjector.Source } }),
            ("unverified", q with { Updates = [q.Updates[0] with { Verified = false }] }),
            ("baseline", q with { Updates = [new(Wallet, 1, true, true, [new(Gil, "Gil", true, null, 116259)])] }),
            ("unknown-before", q with { Updates = [new(Wallet, 1, false, true, [new(Gil, "Gil", true, null, 116259)])] }),
            ("false-currency", q with { Updates = [new(Wallet, 1, false, true, [new(Gil, "Gil", false, 99939, 116259)])] }),
            ("wrong-location", q with { Updates = [new(Bag, 1, false, true, [new(Gil, "Gil", true, 99939, 116259)])] }),
            ("extra-gil-location", q with { Updates = [q.Updates[0], new(Bag, 1, false, true, [new(Gil, "Gil", true, 1, 2)])] }),
            ("outflow", Q(session, -16320)), ("different-total", Q(session, 16321)),
        };
        foreach (var (name, value) in badQuantities) check(!MoneyBonusSet.Matches(value, logs), "Bonus-set quantity guard failed: " + name);
        for (var order = 0; order < 3; order++)
        {
            var matcher = Matcher(session);
            if (order == 0) { matcher.AddQuantity(q); foreach (var log in logs) matcher.AddLog(log); }
            else if (order == 1) { foreach (var log in logs.Reverse()) matcher.AddLog(log); matcher.AddQuantity(q); }
            else { matcher.AddLog(logs[0]); matcher.AddQuantity(q); matcher.AddLog(logs[1]); matcher.AddLog(logs[0]); matcher.AddQuantity(q); }
            check(matcher.Advance(Mono + 2 * Frequency - 1).IsEmpty, "Bonus set escaped full settling interval: " + order);
            var result = matcher.Advance(Mono + 2 * Frequency);
            check(result.Length == 1 && result[0].ContractVersion == MoneyBonusSet.Version && result[0].Flows.Length == 2 && matcher.Status.Matched == 1,
                "Bonus set input ordering or duplicate-input guard failed: " + order);
            check(matcher.Advance(Mono + 5 * Frequency).IsEmpty, "Bonus originals were recycled after successful allocation.");
        }
        foreach (var scenario in new[] { "younger-scalar", "younger-batch", "generic-competitor", "sale-competitor", "unknown-extra", "duplicate-type", "outside-window", "invalidation", "excess" })
        {
            var matcher = Matcher(session); matcher.AddQuantity(q); foreach (var log in logs) matcher.AddLog(log);
            switch (scenario)
            {
                case "younger-scalar": matcher.AddQuantity(Q(session, 4320, 3, Mono + Frequency / 2, 116259, false)); break;
                case "younger-batch": matcher.AddQuantity(Q(session, 16320, 3, Mono + Frequency / 2, 116259, false)); break;
                case "generic-competitor": matcher.AddLog(L(session, 1258, 16320, 3, Mono)); break;
                case "sale-competitor": matcher.AddLog(L(session, 1688, 1, 3, Mono) with { Asset = Tome, Gil = 100 }); break;
                case "unknown-extra": matcher.AddLog(L(session, 2163, 1, 3, Mono) with { Actor = CauseActor.Unknown }); break;
                case "duplicate-type": matcher.AddLog(L(session, 2244, 1, 3, Mono)); break;
                case "outside-window": matcher = Matcher(session); matcher.AddQuantity(q); matcher.AddLog(logs[0]); matcher.AddLog(logs[1] with { MonotonicTicks = Mono - Frequency - 1 }); break;
                case "invalidation": matcher.Invalidate(); break;
                case "excess": matcher.AddLog(L(session, 2163, 1, 3, Mono)); matcher.AddLog(L(session, 2244, 1, 4, Mono)); break;
            }
            check(matcher.Advance(Mono + 2 * Frequency).IsEmpty && matcher.Advance(Mono + 4 * Frequency).IsEmpty,
                "Ambiguous bonus originals were allocated or recycled: " + scenario);
        }
        var independent = Matcher(session);
        independent.AddQuantity(Q(session, 12000)); independent.AddQuantity(Q(session, 4320, 3, Mono + Frequency / 2, 111939, false));
        foreach (var log in logs) independent.AddLog(log);
        check(independent.Advance(Mono + 3 * Frequency).Length == 2, "Two distinct scalar wallet observations were incorrectly fused into one bonus set.");
        await PersistenceAsync(Path.Combine(root, "money-bonus-set"), check);
        Console.WriteLine("Complete Local bonus-set numeric/temporal graph, atomic durable proof, all-log grouping and replay guards passed.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public readonly LedgerSession Session = new(Guid.NewGuid(), Character);
        public readonly string Path;
        public readonly LedgerReader Reader;
        public readonly HistoryFilter All = new(new(At.AddHours(-1), At.AddHours(1)));
        public LedgerWorkspace Writer = null!;
        public CaptureEnvelope Quantity = null!;
        public CauseLog[] Originals = [];
        private bool disposed;
        public Fixture(string path) { Path = path; Reader = new(path, Character, LedgerPurpose.Offline); }
        public static async Task<Fixture> Create(string directory, string scenario = "valid", bool triple = false)
        {
            Directory.CreateDirectory(directory); var f = new Fixture(System.IO.Path.Combine(directory, "ledger.db"));
            f.Writer = await LedgerWorkspace.OpenAsync(f.Path, f.Session, LedgerPurpose.Offline);
            f.Originals = Logs(f.Session); f.Quantity = Q(f.Session);
            if (triple) { f.Originals = [.. f.Originals, L(f.Session, 2163, 500, 3, Mono - 1)]; f.Quantity = Q(f.Session, 16820); }
            if (scenario == "unknown-raw") f.Originals[1] = f.Originals[1] with { Actor = CauseActor.Unknown };
            if (scenario == "far-raw") f.Originals[1] = f.Originals[1] with { MonotonicTicks = Mono + Frequency + 1, ObservedAt = Time(Mono + Frequency + 1) };
            if (scenario == "unapplied") f.Quantity = Q(f.Session, before: 99940);
            var baseline = new CaptureEnvelope(Character, new(f.Session.Id, CharacterInventoryProjector.Source, 1), Time(Mono - 10 * Frequency), Mono - 10 * Frequency,
                "current-view", "Synthetic baseline", [new(Wallet, 1, true, true, [new(Gil, "Gil", true, null, 99939)]),
                    new(Bag, 1, true, true, [new(Tome, "Synthetic physical reward", false, null, 58)])], []);
            await f.StoreRaw([baseline, .. f.Originals.Select(Raw), f.Quantity]);
            if (scenario == "competing-quantity") await f.StoreRaw([Q(f.Session, 4320, 3, Mono + Frequency / 2, 116259, false)]);
            if (scenario == "extra-log") await f.StoreRaw([Raw(L(f.Session, 1258, 16320, 10, Mono))]);
            if (scenario == "item-log") await f.StoreRaw([Raw(L(f.Session, 750, 2, 10, Mono) with { Asset = Tome })]);
            if (scenario == "later-baseline") await f.StoreRaw([baseline with { Id = baseline.Id with { Sequence = 3 },
                ObservedAt = Time(Mono + Frequency), MonotonicTicks = Mono + Frequency, Updates = [new(Wallet, 2, true, true, [new(Gil, "Gil", true, null, 116259)])] }]);
            if (scenario == "capacity")
            {
                var extra = Enumerable.Range(10, 130).Select(i => Raw(L(f.Session, 535, 1, i, Mono) with { Asset = Tome })).ToArray();
                await f.StoreRaw(extra);
            }
            if (scenario is "corrupt-evidence" or "oversized-payload")
            {
                using var db = SqliteRuntime.Open(f.Path, false);
                var sql = scenario == "corrupt-evidence" ? "UPDATE Observations SET evidence='mismatched metadata' WHERE stable_id=$id" :
                    "UPDATE Observations SET payload=payload||$padding WHERE stable_id=$id";
                using var change = SqliteRuntime.Command(db, sql, ("$id", f.Originals[0].Id.ToString()), ("$padding", new string(' ', 4194305)));
                change.ExecuteNonQuery();
            }
            return f;
        }
        public async Task StoreRaw(CaptureEnvelope[] values)
        {
            foreach (var value in values) if (Writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Bonus-set fixture admission failed.");
            await Writer.FlushAsync();
        }
        public async Task<bool> Store(CaptureEnvelope value)
        {
            if (Writer.TryEnqueue(value) != AdmissionResult.Accepted) return false;
            await Writer.FlushAsync();
            var page = await Reader.HistoryAsync(All);
            var detail = await Reader.DetailAsync(page.Items.Single(row => row.Id == value.Id).Commit);
            return detail.FlowVerified.Length == value.Flows.Length && detail.FlowVerified.Length > 0 && detail.FlowVerified.All(valid => valid);
        }
        public async ValueTask DisposeAsync() { if (!disposed) { disposed = true; await Writer.DisposeAsync(); } }
    }

    public static async Task BenchmarkAsync(string root, int count, Action<bool, string> check)
    {
        if (count is < 100 or > 100000) throw new ArgumentOutOfRangeException(nameof(count));
        var timer = Stopwatch.StartNew();
        await using var f = await Fixture.Create(System.IO.Path.Combine(root, "money-receipt-benchmark"));
        var balance = 116259L;
        for (var i = 0; i < count; i++)
        {
            var mono = Mono + (i * 4L + 10) * Frequency;
            var q = Q(f.Session, 1, i + 3, mono, balance, false); balance++;
            var log = L(f.Session, 2246, 1, i + 100, mono);
            var scalar = new CaptureEnvelope(Character, new(f.Session.Id, CauseLogContracts.FlowSource, i + 100), q.ObservedAt, q.MonotonicTicks,
                "quantity-log-match/v1", "Synthetic independent cash benchmark", [], [new(Wallet, Gil, "Gil", true, FlowKind.Acquisition, 1,
                    Confidence.Estimated, true, "Synthetic independent cash benchmark", false, log.Receipt, 0, FlowCause.RouletteBonus, q.Id.ToString(), log.Id.ToString())]);
            foreach (var value in new[] { q, Raw(log), scalar })
                if (f.Writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Cash benchmark input rejected.");
            if (i % 250 == 0) await f.Writer.FlushAsync();
        }
        await f.Writer.FlushAsync(); var write = timer.Elapsed.TotalSeconds; timer.Restart();
        var money = await f.Reader.MoneyFlowAsync(new(At.AddHours(-1), Time(Mono + (count * 4L + 20) * Frequency)));
        check(money.Income(true) == count && money.Income(false) == 0 && money.LastBalance == balance && money.UnresolvedIn == 16320,
            "Cash receipt benchmark dropped or duplicated admitted money originals.");
        var result = new { Count = count, WriteSeconds = write, ReadSeconds = timer.Elapsed.TotalSeconds, Income = money.Income(true),
            Scope = "Synthetic independent cash originals and receipt replay seeks; not game performance" };
        await File.WriteAllTextAsync(System.IO.Path.Combine(root, "money-receipt-benchmark.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(result));
        await MeasureSavedLookupsAsync(f,count,root,check);
    }

    private static async Task PersistenceAsync(string root, Action<bool, string> check)
    {
        await using (var f = await Fixture.Create(System.IO.Path.Combine(root, "valid")))
        {
            var before = await f.Reader.MoneyFlowAsync(f.All.Range);
            var result = Build(f.Quantity, f.Originals);
            check(before.UnresolvedIn == 16320 && before.Income(true) == 0, "Unclassified combined quantity fixture changed before interpretation.");
            check(await f.Store(result), "Complete two-log interpretation failed durable validation.");
            var money = await f.Reader.MoneyFlowAsync(f.All.Range);
            check(money.Income(true) == 16320 && money.Income(false) == 0 && money.UnresolvedIn == 0 && money.ObservedNet == 16320 && money.LastBalance == 116259,
                "Bonus set doubled quantities, left unresolved money or became confirmed income.");
            check(money.Sources.Single(row => row.Cause == FlowCause.RouletteBonus).EstimatedIncome == 12000 &&
                money.Sources.Single(row => row.Cause == FlowCause.AdventurerBonus).EstimatedIncome == 4320, "Bonus source allocation changed numeric amounts.");
            var history = await f.Reader.HistoryAsync(f.All); var quantity = history.Items.Single(row => row.Id == f.Quantity.Id);
            var grouped = await f.Reader.ActivitiesAsync(f.All);
            var activity = grouped.Items.Single(row => row.RootCommit == quantity.Commit);
            var detail = await f.Reader.ActivityDetailAsync(quantity.Commit, grouped.Fence, grouped.Dataset, grouped.Revision);
            check(activity.EvidenceCount == 4 && detail.Records.Length == 4 && f.Originals.All(log => detail.Records.Any(row => row.Item.Id == log.Id)),
                "Grouped bonus evidence hid the second log or duplicated original members.");
            check(grouped.Items.All(row => !f.Originals.Any(log => history.Items.Single(item => item.Id == log.Id).Commit == row.RootCommit)),
                "A linked non-first bonus log remained an orphan activity.");
            foreach (var cause in new[] { FlowCause.RouletteBonus, FlowCause.AdventurerBonus })
            {
                var selected = money.History(cause); var raw = await f.Reader.HistoryAsync(selected); var groups = await f.Reader.ActivitiesAsync(selected);
                check(raw.Items.Length == 2 && groups.Items.Length == 1 && groups.Items[0].EvidenceCount == 4,
                    "Bonus source drilldown lost complete original evidence: " + cause);
                var allocation = money.Sources.Single(row=>row.Cause==cause);
                var receipt = raw.Items.Single(row=>row.Id.Source==CauseLogContracts.FlowSource);
                check(raw.Items.Single(row=>row.Id==quantity.Id).SelectedMoney is null && receipt.SelectedMoney==allocation &&
                    raw.Items.Sum(row=>row.SelectedMoney?.Income(true)??0)==groups.Items[0].SelectedMoney!.Income(true),
                    "Quantity evidence counted as a second source payment: "+cause);
                var ranked=await f.Reader.SourceGilAsync(selected,money.Fence,money.Dataset,money.Revision);
                check(ranked.Records==1&&ranked.Total==allocation&&ranked.Increases==1&&ranked.Decreases==0&&
                    ranked.LargestIncreases.Single().Commit==receipt.Commit&&ranked.LargestIncreases.Single().Amount==allocation&&
                    ranked.LargestDecreases.IsEmpty,"Linked parent or another bonus leaked into source review: "+cause);
                foreach(var empty in new[]{money.History(cause,false),selected with{QuantityRecordsOnly=true}})
                {
                    var excluded=await f.Reader.SourceGilAsync(empty,money.Fence,money.Dataset,money.Revision);
                    check(excluded.Records==0&&excluded.Total.Income(true)==0&&excluded.LargestIncreases.IsEmpty&&
                        excluded.LargestDecreases.IsEmpty,"An excluded classification appeared in the source ranking: "+cause);
                }
                var prior=await f.Reader.SourceGilAsync(selected,before.Fence,before.Dataset,before.Revision);
                check(prior.Records==0&&prior.Total.EstimatedIncome==0,"Ranking borrowed a later bonus classification: "+cause);
                var first=await f.Reader.HistoryAsync(selected,1,fence:money.Fence);
                var second=await f.Reader.HistoryAsync(selected,1,first.Next,first.Fence,first.Dataset,first.Revision);
                check(first.Items.Single()==receipt&&second.Items.Single()==quantity&&second.Next is null,
                    "Paging separated a receipt from its non-contributing evidence incorrectly.");
                check((await f.Reader.HistoryAsync(selected,fence:before.Fence)).Items.IsEmpty&&
                    (await f.Reader.HistoryAsync(money.History(cause,false))).Items.IsEmpty,
                    "Earlier or confirmed-only raw view borrowed an estimated interpretation.");
                var evidenceOnly=await f.Reader.HistoryAsync(selected with{QuantityRecordsOnly=true});
                check(evidenceOnly.Items.Length==1&&evidenceOnly.Items.Single()==quantity&&evidenceOnly.Items[0].SelectedMoney is null,
                    "Restricting to quantity evidence copied a later classified amount to its parent.");
                var frozenDetail=await f.Reader.DetailAsync(receipt.Commit,dataset:raw.Dataset,revision:raw.Revision,fence:raw.Fence);
                check(frozenDetail.Item.SelectedMoney is null && frozenDetail.Original?.Flows.Length==2 &&
                    frozenDetail.Original.Flows.Sum(leg=>leg.Quantity)==16320,
                    "Raw source display altered the original classification or removed the simultaneous source.");
                check(groups.Items[0].SelectedMoney == money.Sources.Single(row => row.Cause == cause) &&
                    groups.Items[0].Amounts.Single(amount => amount.Asset == Gil).Change == 16320 &&
                    groups.Items[0].Amounts.SequenceEqual(activity.Amounts) && groups.Items[0].Causes.Length == 2,
                    "Selected contribution did not preserve the complete original and its other source: " + cause);
                check((await f.Reader.ActivitiesAsync(money.History(cause, false))).Items.IsEmpty,
                    "Estimated combined reward entered confirmed-only history: " + cause);
            }
            check((await f.Reader.HistoryAsync(money.UnresolvedHistory())).Items.IsEmpty, "Interpreted bonus parent remained in unresolved-only list.");
            var statistics = await f.Reader.StatisticsAsync(f.All, StatisticsPeriod.Day, TimeZoneInfo.Utc);
            check(statistics.Rows.Sum(row => row.Estimated.Acquired) == 16320, "Statistics inflated a complete bonus set.");
            foreach (var bonus in statistics.Rows.Where(r => r.Asset == Gil && r.Estimated.Acquired > 0))
            {
                var filter = f.All.ForStatistics(bonus);
                var raw = await f.Reader.HistoryAsync(filter);
                var groups = await f.Reader.ActivitiesAsync(filter);
                check(raw.Items.Length == 2 && raw.Items.Contains(quantity) && groups.Items.Single().RootCommit == quantity.Commit &&
                    groups.Items.Single().EvidenceCount == 4, "Statistics lost the linked parent of " + bonus.Cause);
                check((await f.Reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.Single() == bonus,
                    "Statistics added a sibling amount from the combined observation.");
                var unknown = filter with { StatisticsFlow = new(true, FlowCause.Unspecified) };
                check(!(await f.Reader.HistoryAsync(unknown)).Items.Contains(quantity) &&
                    !(await f.Reader.ActivitiesAsync(unknown)).Items.Any(item => item.RootCommit == quantity.Commit),
                    "Replaced raw unknown was promoted into another statistics row.");
            }
            var trend = await f.Reader.MoneyTrendAsync(f.All.Range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
            check(trend.Points.Sum(point => point.Amounts.EstimatedIncome) == 16320, "Money trend inflated or lost bonus allocations.");
            var beforeTrend = await f.Reader.MoneyTrendAsync(f.All.Range, StatisticsPeriod.Day, TimeZoneInfo.Utc, fence:before.Fence);
            check(beforeTrend.Sources.IsEmpty && beforeTrend.Points.Sum(p=>p.UnresolvedIn)==16320,
                "A later automatic interpretation leaked into the older trend snapshot.");
            foreach (var source in money.Sources)
            {
                var chart = trend.ForSource(source.Cause, true);
                var point = chart.Points.Single(p=>p.HasEvidence);
                var filter = chart.History(point);
                var members = await f.Reader.ActivitiesAsync(filter, fence:chart.Fence, dataset:chart.Dataset, revision:chart.Revision);
                check(point.Amounts.Income(true)==source.EstimatedIncome && point.FlowLegs==1 &&
                    trend.OffersHistory(filter) && !trend.OffersHistory(filter with{MoneyScope=MoneyHistoryScope.ConfirmedSource}),
                    "Combined event entered the wrong source or confidence group.");
                check(members.Items.Single().SelectedMoney==source && members.Items.Single().EvidenceCount==4 &&
                    members.Items.Single().Amounts.Single(a=>a.Asset==Gil).Change==16320,
                    "Source chart history lost the complete original quantity and its two receipts.");
            }
            check(!await f.Store(result with { Id = result.Id with { Sequence = 2 } }), "Bonus interpretation replay counted again.");
            using (var db = SqliteRuntime.Open(f.Path, true))
            for (var slot = 0; slot < MoneyBonusSet.MaximumLogs; slot++)
            {
                var plans = new List<string>();
                using var command = SqliteRuntime.Command(db, "EXPLAIN QUERY PLAN " + LedgerWriter.CauseLogClaimSql(slot),
                    ("$current", "synthetic-new-original"), ("$log", "synthetic-unclaimed-original"));
                using var rows = command.ExecuteReader(); while (rows.Read()) plans.Add(rows.GetString(3));
                var index = slot == 0 ? "ix_cause_log" : "ix_cause_log" + slot;
                check(plans.Any(plan => plan.Contains("SEARCH o USING INDEX " + index + " (<expr>=", StringComparison.Ordinal)) &&
                    !plans.Any(plan => plan.StartsWith("SCAN o", StringComparison.Ordinal)), "Replay guard lost its selective index seek: " + slot);
                var receiptPlans = new List<string>();
                using var receipt = SqliteRuntime.Command(db, "EXPLAIN QUERY PLAN " + LedgerWriter.CauseReceiptClaimSql(slot),
                    ("$s", f.Session.Id.ToString("N")), ("$current", "synthetic-new-original"), ("$receipt", Guid.NewGuid().ToString()));
                using var receiptRows = receipt.ExecuteReader(); while (receiptRows.Read()) receiptPlans.Add(receiptRows.GetString(3));
                check(receiptPlans.Any(plan => plan.Contains("SEARCH o USING INDEX ix_cause_receipt" + slot + " (<expr>=", StringComparison.Ordinal)) &&
                    !receiptPlans.Any(plan => plan.StartsWith("SCAN o", StringComparison.Ordinal)), "Money receipt guard regressed to full history scan: " + slot);
            }
            var next = Q(f.Session, 12000, 3, Mono + 5 * Frequency, 116259, false); await f.StoreRaw([next]);
            var used = f.Originals[0]; // Roulette is the non-first log in canonical type order.
            CaptureEnvelope Scalar(CauseLog log, long seq) => new(Character, new(f.Session.Id, CauseLogContracts.FlowSource, seq), next.ObservedAt, next.MonotonicTicks,
                "quantity-log-match/v1", "Synthetic original replay probe", [], [new(Wallet, Gil, "Gil", true, FlowKind.Acquisition, 12000,
                    Confidence.Estimated, true, "Synthetic original replay probe", false, log.Receipt, 0, FlowCause.RouletteBonus, next.Id.ToString(), log.Id.ToString())]);
            check(!await f.Store(Scalar(used, 3)), "Non-first bundle log was reused by legacy scalar proof.");
            var fork = used with { Id = used.Id with { Sequence = 50 }, MonotonicTicks = next.MonotonicTicks, ObservedAt = next.ObservedAt };
            await f.StoreRaw([Raw(fork)]);
            check(!await f.Store(Scalar(fork, 4)), "Forked receipt identity replayed an accepted bonus.");
            var fresh = fork with { Id = fork.Id with { Sequence = 51 }, Receipt = Guid.NewGuid() }; await f.StoreRaw([Raw(fresh)]);
            check(await f.Store(Scalar(fresh, 5)), "Independent later same-amount reward was globally deduplicated.");
            check((await f.Reader.MoneyFlowAsync(f.All.Range)).Income(true) == 28320, "Rejected replay changed subsequent valid money totals.");
            await f.DisposeAsync();
            using (var db = SqliteRuntime.Open(f.Path, false)) SqliteRuntime.Execute(db, "DROP INDEX ix_cause_log1; DROP INDEX ix_cause_log2;");
            var bytes = File.ReadAllBytes(f.Path);
            var legacy = await f.Reader.ActivitiesAsync(f.All);
            check(legacy.Items.Single(row => row.RootCommit == quantity.Commit).EvidenceCount == 4 && bytes.SequenceEqual(File.ReadAllBytes(f.Path)),
                "Legacy read-only fallback lost all-log evidence or created indexes.");
            var originalSource=money.History(FlowCause.RouletteBonus);
            var pinned=await f.Reader.HistoryAsync(originalSource,fence:money.Fence,dataset:money.Dataset,revision:money.Revision);
            var latest=await f.Reader.HistoryAsync(originalSource);
            check(pinned.Items.Length==2&&pinned.Items.Count(i=>i.SelectedMoney is not null)==1&&
                latest.Items.Count(i=>i.SelectedMoney is not null)==2&&latest.Items.Sum(i=>i.SelectedMoney?.EstimatedIncome??0)==24000&&
                bytes.SequenceEqual(File.ReadAllBytes(f.Path)),"Indexed fallback duplicated rejected receipts or wrote during a read.");
            var firstRank=await f.Reader.SourceGilAsync(originalSource,money.Fence,money.Dataset,money.Revision);
            var laterRank=await f.Reader.SourceGilAsync(originalSource,latest.Fence,latest.Dataset,latest.Revision);
            check(firstRank.Records==1&&laterRank.Records==2&&laterRank.Total.EstimatedIncome==24000&&
                laterRank.LargestIncreases[0].Commit>firstRank.LargestIncreases[0].Commit&&bytes.SequenceEqual(File.ReadAllBytes(f.Path)),
                "Ranked evidence duplicate or accepted data changed during index fallback.");
            var backup = await LedgerDataManagement.BackupAsync(f.Reader, System.IO.Path.Combine(root, "backup"));
            var backed = new LedgerReader(System.IO.Path.Combine(backup.Directory, "ledger.db"), Character, LedgerPurpose.Offline);
            check((await backed.MoneyFlowAsync(f.All.Range)).Income(true) == 28320, "Backup lost complete bonus proof or replay rejections.");
        }
        await using (var f = await Fixture.Create(System.IO.Path.Combine(root, "triple"), triple: true))
        {
            check(await f.Store(Build(f.Quantity, f.Originals)), "Three-log complete bonus set failed durable validation.");
            var groups = await f.Reader.ActivitiesAsync(f.All); var history = await f.Reader.HistoryAsync(f.All);
            check(groups.Items.Length == 2 && groups.Items.Single(row => row.RootCommit == history.Items.Single(item => item.Id == f.Quantity.Id).Commit).EvidenceCount == 5,
                "Third log did not join complete original evidence.");
            var full=await f.Reader.MoneyFlowAsync(f.All.Range);
            foreach(var expected in full.Sources)
            {
                var raw=await f.Reader.HistoryAsync(full.History(expected.Cause));
                var displayed=await f.Reader.ActivitiesAsync(full.History(expected.Cause));
                check(raw.Items.Length==2&&raw.Items.Single(i=>i.Id==f.Quantity.Id).SelectedMoney is null&&
                    raw.Items.Single(i=>i.SelectedMoney is not null).SelectedMoney==expected&&
                    displayed.Items.Single().SelectedMoney==expected&&displayed.Items[0].EvidenceCount==5,
                    "Three-part bonus failed single-source contribution readout: "+expected.Cause);
                var ranked=await f.Reader.SourceGilAsync(full.History(expected.Cause),full.Fence,full.Dataset,full.Revision);
                check(ranked.Records==1&&ranked.LargestIncreases.Single().Amount==expected&&ranked.Total==expected,
                    "Three unrelated bonus allocations merged into one ranking amount.");
            }
            var next = Q(f.Session, 12000, 3, Mono + 5 * Frequency, 116759, false); await f.StoreRaw([next]);
            var old = f.Originals[0];
            var replay = new CaptureEnvelope(Character, new(f.Session.Id, CauseLogContracts.FlowSource, 2), next.ObservedAt, next.MonotonicTicks,
                "quantity-log-match/v1", "Third-slot replay probe", [], [new(Wallet, Gil, "Gil", true, FlowKind.Acquisition, 12000,
                    Confidence.Estimated, true, "Third-slot replay probe", false, old.Receipt, 0, FlowCause.RouletteBonus, next.Id.ToString(), old.Id.ToString())]);
            check(!await f.Store(replay), "Third-slot bonus log escaped legacy replay protection.");
        }
        foreach (var scenario in new[] { "unknown-raw", "far-raw", "unapplied", "competing-quantity", "extra-log", "item-log", "later-baseline", "capacity", "corrupt-evidence", "oversized-payload" })
        {
            await using var f = await Fixture.Create(System.IO.Path.Combine(root, scenario), scenario);
            var assumed = Logs(f.Session); // Force submission of a proof even though saved originals/graph disagree.
            var forged = Build(f.Quantity, assumed);
            forged = forged with { Flows = forged.Flows.Select(leg => leg with { ReceiptId = f.Originals.Single(log => log.Id.ToString() == leg.CauseObservation).Receipt }).ToImmutableArray() };
            check(!await f.Store(forged) && (await f.Reader.MoneyFlowAsync(f.All.Range)).Income(true) == 0,
                "Writer trusted submitted bonus legs without full saved proof: " + scenario);
        }
        foreach (var scenario in new[] { "confirmed", "partial", "duplicate", "wrong-amount", "wrong-cause", "wrong-receipt", "wrong-unit", "wrong-name", "wrong-kind", "outflow", "unverified", "wrong-ordinal", "wrong-parent", "legacy-version" })
        {
            await using var f = await Fixture.Create(System.IO.Path.Combine(root, "forged-" + scenario));
            var valid = Build(f.Quantity, f.Originals); var first = valid.Flows[0]; var second = valid.Flows[1];
            var bad = scenario switch
            {
                "confirmed" => first with { Confidence = Confidence.Confirmed }, "wrong-amount" => first with { Quantity = first.Quantity + 1 },
                "wrong-cause" => first with { Cause = FlowCause.GilObtained }, "wrong-receipt" => first with { ReceiptId = Guid.NewGuid() },
                "wrong-unit" => first with { IsCurrency = false }, "wrong-name" => first with { Name = "Invented label" },
                "wrong-kind" => first with { Kind = FlowKind.Transfer }, "outflow" => first with { IsOutflow = true },
                "unverified" => first with { QuantityVerified = false }, "wrong-ordinal" => first with { ReceiptLeg = 1 },
                "wrong-parent" => first with { QuantityObservation = "foreign-parent" }, _ => first,
            };
            var forged = valid with { Flows = scenario == "partial" ? [first] : scenario == "duplicate" ? [first, first] : [bad, second],
                ContractVersion = scenario == "legacy-version" ? "quantity-log-match/v1" : valid.ContractVersion };
            check(!await f.Store(forged), "Forged bonus set passed atomic durable proof: " + scenario);
            var money = await f.Reader.MoneyFlowAsync(f.All.Range);
            check(money.Income(true) == 0 && money.UnresolvedIn == 16320 && money.LastBalance == 116259,
                "Rejected bonus set partially changed source totals or quantity state: " + scenario);
        }
    }
}
