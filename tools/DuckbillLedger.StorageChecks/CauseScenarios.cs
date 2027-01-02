using System.Collections.Immutable;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CauseScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 7100);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 4220), Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-5);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private static LedgerDomain Domain(int container = 0) => new("character", Character.ContentId, container);
    private static CauseLog Log(LedgerSession s, long seq = 1, uint id = 535, long mono = 1100, long qty = 1, long gil = 0, CauseActor actor = CauseActor.Local) =>
        new(new(s.Id, CauseLogContracts.LogSource, seq), Guid.NewGuid(), id, actor, Item, qty, gil, At.AddMilliseconds(mono), mono);
    private static CaptureEnvelope Q(LedgerSession s, long seq = 1, long mono = 1000, long delta = -1) =>
        new(s.Character, new(s.Id, CharacterInventoryProjector.Source, seq), At.AddMilliseconds(mono), mono, "current-view", "offline",
            [new(Domain(), 1, false, true, [new(Item, "item", false, 100, 100 + delta)])], []);
    private static CaptureEnvelope Raw(LedgerSession s, CauseLog log) =>
        new(s.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
    private static CharacterInventoryFrame Frame(long item, long gil) => new([
        new(0, item == 0 ? [default] : [new InventoryValue(Item, item)]), new(1, [default]), new(2, [default]), new(3, [default])], gil);
    private static CharacterCauseMatcher Matcher(LedgerSession s) { var value = new CharacterCauseMatcher(1000); value.Begin(s); return value; }
    private static CaptureEnvelope Match(LedgerSession s, CaptureEnvelope q, CauseLog log)
    { var m = Matcher(s); m.AddQuantity(q); m.AddLog(log); return m.Advance(q.MonotonicTicks + 2000).Single(); }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), Character);
        var q = Q(s); var log = Log(s);
        check(CauseLogContracts.Expected.Count == 103 && !CauseLogContracts.Validate(535, "changed") && !CauseLogContracts.Validate(503, null), "Expected log catalog changed or a changed/start/failure log contract enabled.");
        check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Unknown }) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Other }), "Unknown/other actor use classified as local.");
        check(!CauseLogContracts.IsValid(log with { LogId = 503 }) && !CauseLogContracts.IsValid(log with { Quantity = 2 }) && !CauseLogContracts.IsValid(log with { Gil = 1 }), "Unsupported use contract/quantity accepted.");
        check(!CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.EventItem, 4220) }) && !CauseLogContracts.IsValid(log with { MonotonicTicks = -1 }), "Namespace or invalid clock accepted.");
        var m = Matcher(s); m.AddQuantity(q); m.AddLog(log);
        check(m.Advance(2999).IsEmpty, "Cause claimed before both matching windows settled.");
        var use = m.Advance(3000).Single(); var leg = use.Flows.Single();
        check(use.IsValid && use.Updates.IsEmpty && leg is { Cause: FlowCause.ItemUse, Kind: FlowKind.Expenditure, Quantity: 1, Confidence: Confidence.Confirmed, IsOutflow: true }, "Local use did not produce a separated confirmed flow.");
        check(leg.QuantityObservation == q.Id.ToString() && leg.CauseObservation == log.Id.ToString() && use.ObservedAt == q.ObservedAt && use.MonotonicTicks == q.MonotonicTicks, "Cause lost parents or shifted the accounting period.");
        check(m.Advance(9000).IsEmpty, "Settled use emitted twice.");
        m = Matcher(s); m.AddLog(log); m.AddQuantity(q);
        check(m.Advance(3000).Length == 1, "Log-before-quantity ordering failed.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log with { MonotonicTicks = 100 });
        check(m.Advance(3000).Length == 1, "Quantity-after-log ordering failed.");
        m = Matcher(s); m.AddQuantity(q); m.AddQuantity(q); m.AddLog(log); m.AddLog(log);
        check(m.Status.Quantities == 1 && m.Status.Logs == 1 && m.Advance(3000).Length == 1, "Stable retry duplicated a candidate.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log); m.AddLog(Log(s, seq: 2));
        check(m.Advance(3000).IsEmpty && m.Status.Ambiguous == 1, "Multiple equal receipts arbitrarily selected one.");
        m = Matcher(s); m.AddQuantity(q); m.AddQuantity(Q(s, 2, 2000)); m.AddLog(log with { MonotonicTicks = 1500 });
        check(m.Advance(3000).IsEmpty && m.Advance(4000).IsEmpty && m.Status.Ambiguous == 2, "Ambiguous receipt recycled after an older candidate expired.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log); var first = m.Advance(3000);
        m.AddQuantity(Q(s, 2, 5000)); m.AddLog(Log(s, seq: 2, mono: 5100));
        check(first.Length == 1 && m.Advance(7000).Length == 1 && m.Status.Matched == 2, "Equal-value real operations were deduplicated.");
        m = Matcher(s); m.AddQuantity(Q(s, delta: -2)); m.AddLog(log);
        check(m.Advance(3000).IsEmpty && m.Status.Unmatched == 1, "Unequal net quantity accepted.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log with { MonotonicTicks = 2001 });
        check(m.Advance(4000).IsEmpty, "Out-of-window log accepted.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log); m.Invalidate();
        check(m.Advance(3000).IsEmpty && m.Status.Dropped == 2, "Gap retained a cause candidate.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log); m.Begin(new(Guid.NewGuid(), new(GameRegion.Korea, 7101)));
        check(!m.AddQuantity(q) && !m.AddLog(log) && m.Advance(9000).IsEmpty, "Character/session evidence leaked.");
        m = Matcher(s); m.AddLog(log); m.AddQuantity(q with { Updates = [new(Domain(), 2, true, true, [new(Item, "item", false, null, 99)])] });
        check(m.Advance(3000).IsEmpty && m.Status.Logs == 0, "Starting/reconciliation baseline became a use.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log with { Asset = new(AssetNamespace.Item, Item.Id, true) });
        check(m.Advance(3000).IsEmpty, "HQ and normal quantities were correlated.");
        var split = Q(s, delta: 1) with { Updates = [new(Domain(), 1, false, true, [new(Item, "item", false, 0, 1)]), new(Domain(1), 1, false, true, [new(Item, "item", false, 0, 1)])] };
        var gain = Match(s, split, Log(s, id: 751, qty: 2));
        check(gain.Flows.Length == 2 && gain.Flows.All(f => f.Cause == FlowCause.ItemObtained && f.Confidence == Confidence.Estimated) && gain.Flows.Sum(f => f.Quantity) == 2,
            "Split-domain acquisition lost real locations or double-counted.");
        m = Matcher(s); m.AddQuantity(split with { Updates = [new(Domain(), 1, false, true, [new(Item, "item", false, 10, 8)]), new(Domain(1), 1, false, true, [new(Item, "item", false, 0, 1)])] }); m.AddLog(log);
        check(m.Advance(3000).IsEmpty, "Simultaneous internal move assigned an arbitrary use origin.");
        var saleQ = q with { Updates = q.Updates.Add(new(Domain(2000), 1, false, true, [new(Gil, "gil", true, 100, 117)])) };
        var sale = Match(s, saleQ, Log(s, id: 1688, gil: 17, actor: CauseActor.Unknown));
        check(sale.Flows.Length == 2 && sale.Flows.All(f => f.Cause == FlowCause.NpcSale && f.Confidence == Confidence.Estimated) && sale.Flows.Single(f => f.Asset == Gil).Kind == FlowKind.Acquisition,
            "Unknown-owner NPC sale became confirmed or inverted gil.");
        var purchaseQ = Q(s, delta: 1) with { Updates = [new(Domain(), 1, false, true, [new(Item, "item", false, 1, 2)]), new(Domain(2000), 1, false, true, [new(Gil, "gil", true, 117, 100)])] };
        check(Match(s, purchaseQ, Log(s, id: 1687, gil: 17, actor: CauseActor.Unknown)).Flows.All(f => f.Cause == FlowCause.NpcPurchase && f.Confidence == Confidence.Estimated), "NPC purchase confidence failed.");
        m = Matcher(s); m.AddQuantity(saleQ); m.AddLog(Log(s, id: 1688, gil: 18, actor: CauseActor.Unknown));
        check(m.Advance(3000).IsEmpty, "NPC sale with a different gil amount accepted.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(Log(s, id: 1688, gil: 17, actor: CauseActor.Unknown));
        check(m.Advance(3000).IsEmpty, "Sale without its wallet change accepted.");
        m = Matcher(s); for (var i = 1; i <= 129; i++) m.AddQuantity(Q(s, i));
        check(m.Status.Quantities == 0 && m.Status.Dropped == 129, "Quantity candidate capacity unbounded.");
        m = Matcher(s); for (var i = 1; i <= 129; i++) m.AddLog(Log(s, i));
        check(m.Status.Logs == 0 && m.Status.Dropped == 129, "Log candidate capacity unbounded.");
        var legacy = new FlowLeg(Domain(), Item, "item", false, FlowKind.Expenditure, 1, Confidence.Confirmed, true, "legacy");
        var json = JsonSerializer.Serialize(legacy);
        check(!json.Contains("\"Cause\"") && !json.Contains("QuantityObservation") && JsonSerializer.Deserialize<FlowLeg>(json)!.Cause == FlowCause.Unspecified,
            "Optional cause fields changed legacy serialized content.");
        var large = q with { Updates = [new(Domain(), 1, false, true, Enumerable.Range(1, 511).Select(i =>
            new BalanceValue(new(AssetNamespace.Item, (uint)i), new string('x', 256), false, 0, 1)).ToImmutableArray())] };
        m = Matcher(s); check(m.AddQuantity(large) && !m.AddQuantity(large with { Id = large.Id with { Sequence = 2 } }) && m.Status.Dropped == 2,
            "Retained quantity candidate bytes exceeded the matching budget.");
        await PersistenceAsync(Path.Combine(root, "cause-storage"), s, check);
        await CauseQueueAsync(Path.Combine(root, "cause-queue"), s, check);
        await PipelineAsync(s, large, check);
        var timings = new List<double>(); long allocations = 0;
        for (var run = 0; run < 10; run++)
        {
            m = Matcher(s); for (var i = 1; i <= 128; i++) { m.AddQuantity(Q(s, i)); m.AddLog(Log(s, i)); }
            var start = Stopwatch.GetTimestamp(); var beforeAllocation = GC.GetAllocatedBytesForCurrentThread();
            var results = m.Advance(3000); allocations += GC.GetAllocatedBytesForCurrentThread() - beforeAllocation;
            timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (!results.IsEmpty) throw new InvalidOperationException("Ambiguous saturation benchmark produced a cause.");
        }
        await File.WriteAllTextAsync(Path.Combine(root, "cause-benchmark.json"), JsonSerializer.Serialize(new
        { Quantities = 128, Logs = 128, ValuesPerQuantity = 1, Runs = 10, MeanMs = timings.Average(), MaximumMs = timings.Max(), MeanAllocatedBytes = allocations / 10,
            Scope = "Synthetic managed matching only; executes on the cause worker in product, not game performance" }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Cause contract, one-to-one matching, parent proof and derived aggregation checks passed.");
    }

    private static async Task PersistenceAsync(string root, LedgerSession s, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Character);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var p = new CharacterInventoryProjector(2000); p.Begin(s);
        writer.TryEnqueue(p.Project(Frame(10, 100), At, 0).Observation!);
        var q = p.Project(Frame(9, 100), At.AddSeconds(1), 1000).Observation!;
        var log = Log(s);
        writer.TryEnqueue(q); writer.TryEnqueue(Raw(s, log)); var use = Match(s, q, log); writer.TryEnqueue(use);
        await writer.FlushAsync();
        var d = await reader.DashboardAsync(All);
        check(d.Holdings.Single(h => h.Asset == Item).Quantity == 9 && d.Totals.Single().Expended == 1 && d.UnconfirmedFlows == 0, "Confirmed use changed balances twice or failed aggregation.");
        var detail = await reader.DetailAsync(d.Recent.Single(h => h.Id == use.Id).Commit);
        check(detail.FlowVerified.Single() && detail.Original!.Flows.Single().Cause == FlowCause.ItemUse && detail.Original.Flows[0].QuantityObservation == q.Id.ToString(), "Stored cause lost verification or evidence parents.");
        check((await reader.DashboardAsync(new(new(At.AddSeconds(1), At.AddSeconds(1).AddTicks(1))))).Totals.Single().Expended == 1 &&
            (await reader.DashboardAsync(new(new(At.AddSeconds(1).AddTicks(-1), At.AddSeconds(1))))).Totals.IsEmpty, "Derived flow shifted period boundaries.");
        writer.TryEnqueue(use); await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Totals.Single().Expended == 1, "Same derived observation retry counted twice.");
        writer.TryEnqueue(use with { Id = use.Id with { Sequence = 2 } }); await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Totals.Single().Expended == 1, "Receipt retry under a new observation ID counted twice.");
        var saleQ = p.Project(Frame(8, 117), At.AddSeconds(4), 4000).Observation!;
        var saleLog = Log(s, 2, 1688, 4100, gil: 17, actor: CauseActor.Unknown);
        writer.TryEnqueue(saleQ); writer.TryEnqueue(Raw(s, saleLog)); await writer.FlushAsync();
        var before = await reader.DashboardAsync(All);
        var sale = Match(s, saleQ, saleLog) with { Id = new(s.Id, CauseLogContracts.FlowSource, 3) };
        writer.TryEnqueue(sale); await writer.FlushAsync(); d = await reader.DashboardAsync(All);
        check(d.Totals.Single().Expended == 1 && d.Totals.All(t => t.Asset != Gil), "Estimated NPC sale entered confirmed income.");
        check(d.UnconfirmedFlows == before.UnconfirmedFlows + 1, "Original unknown gil plus two derived legs counted as three unresolved changes.");
        var statistics = await reader.StatisticsAsync(All, StatisticsPeriod.Month, TimeZoneInfo.Utc);
        check(statistics.Rows.Where(r => r.Cause == FlowCause.ItemUse).Sum(r => r.Confirmed.Expended) == 1 &&
            statistics.Rows.Where(r => r.Cause == FlowCause.NpcSale && r.Asset == Gil).Sum(r => r.Estimated.Acquired) == 17 &&
            // This fixture deliberately persisted one rejected duplicate-receipt leg above.
            // Keep that rejection visible, while suppressing the replaced raw unknown gil leg.
            statistics.Rows.Sum(r => r.UnresolvedLegs) == 1 && !statistics.Rows.Any(r => r.Cause == FlowCause.Unspecified && r.UnresolvedLegs > 0),
            "Period statistics duplicated linked raw unknown evidence or promoted estimated sale into confirmed income.");
        check(d.Holdings.Single(h => h.Asset == Item).Quantity == 8 && d.Holdings.Single(h => h.Asset == Gil).Quantity == 117, "Supplementary sale reapplied a balance.");
        var allDetails = await reader.DetailAsync((await reader.HistoryAsync(All)).Items.Single(h => h.Id == saleQ.Id).Commit);
        check(allDetails.Original!.Flows.Single().Kind == FlowKind.Unknown, "Original quantity interpretation was rewritten.");
        long seq = 10;
        foreach (var (label, changed) in new (string, FlowLeg)[]
        {
            ("missing parent", use.Flows[0] with { QuantityObservation = "missing" }),
            ("missing log", use.Flows[0] with { CauseObservation = "missing" }),
            ("wrong quantity", use.Flows[0] with { Quantity = 2 }),
            ("wrong cause", use.Flows[0] with { Cause = FlowCause.ItemObtained }),
            ("missing links", use.Flows[0] with { QuantityObservation = null, CauseObservation = null }),
        })
        {
            var invalid = use with { Id = use.Id with { Sequence = ++seq }, Flows = [changed] };
            writer.TryEnqueue(invalid); await writer.FlushAsync();
            var row = (await reader.HistoryAsync(All)).Items.Single(h => h.Id == invalid.Id);
            check(!(await reader.DetailAsync(row.Commit)).FlowVerified.Single() && row.Confidence == Confidence.Unclassified && row.HasGap,
                "Forged cause proof accepted or appeared confirmed: " + label);
        }
        var invalidQ = Q(s, 50, 8000) with { Updates = [new(Domain(), 1, false, true, [new(Item, "item", false, 999, 998)])] };
        var invalidLog = Log(s, 50, mono: 8100);
        writer.TryEnqueue(invalidQ); writer.TryEnqueue(Raw(s, invalidLog));
        var rejectedParent = Match(s, invalidQ, invalidLog) with { Id = new(s.Id, CauseLogContracts.FlowSource, ++seq) };
        writer.TryEnqueue(rejectedParent); await writer.FlushAsync();
        check(!(await reader.DetailAsync((await reader.HistoryAsync(All)).Items.Single(h => h.Id == rejectedParent.Id).Commit)).FlowVerified.Single(), "Unapplied quantity parent entered confirmed totals.");
        check((await reader.DashboardAsync(All)).Totals.Single().Expended == 1, "Invalid parent proofs inflated totals.");
        var partlyApplied = Q(s, 70, 10000, 1) with { Updates = [new(Domain(), 2, true, true, [new(Item, "item", false, null, 8)]), new(Domain(1), 2, true, true, [])] };
        writer.TryEnqueue(partlyApplied);
        var partialQ = Q(s, 71, 11000, 1) with { Updates = [new(Domain(), 2, false, true, [new(Item, "item", false, 8, 9)]),
            new(Domain(1), 2, false, true, [new(Item, "item", false, 99, 100)])] };
        var partialLog = Log(s, 71, 751, 11100, qty: 2);
        writer.TryEnqueue(partialQ); writer.TryEnqueue(Raw(s, partialLog));
        var partialFlow = Match(s, partialQ, partialLog) with { Id = new(s.Id, CauseLogContracts.FlowSource, ++seq) };
        writer.TryEnqueue(partialFlow); await writer.FlushAsync();
        check((await reader.DetailAsync((await reader.HistoryAsync(All)).Items.Single(h => h.Id == partialFlow.Id).Commit)).FlowVerified.All(v => !v),
            "One accepted domain caused partial verification of an incomplete receipt.");
        var gainQ = Q(s, 80, 13000, 1) with { Updates = [new(Domain(), 2, false, true, [new(Item, "item", false, 9, 10)])] };
        var gainLog = Log(s, 80, 750, 13100);
        writer.TryEnqueue(gainQ); writer.TryEnqueue(Raw(s, gainLog));
        var gainFlow = Match(s, gainQ, gainLog) with { Id = new(s.Id, CauseLogContracts.FlowSource, ++seq) };
        var inflatedGain = gainFlow with { Flows = gainFlow.Flows.Select(f => f with { Confidence = Confidence.Confirmed }).ToImmutableArray() };
        writer.TryEnqueue(inflatedGain); await writer.FlushAsync();
        check(!(await reader.DetailAsync((await reader.HistoryAsync(All)).Items.Single(h => h.Id == inflatedGain.Id).Commit)).FlowVerified.Single() &&
            (await reader.DashboardAsync(All)).Totals.Single().Acquired == 0,
            "Obtain message without previous-owner proof entered confirmed income.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Character)).LastCommit == writer.Status.LastCommit, "Cause evidence broke consistent backup validation.");
        using (var db = SqliteRuntime.Open(path, true))
            check(SqliteRuntime.Long(db, "PRAGMA user_version") == 1 && SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name='ix_cause_parent'") == 1, "Optional cause index changed format or was missing.");
        await writer.DisposeAsync();
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "DROP INDEX ix_cause_parent");
        check((await reader.DashboardAsync(All)).Totals.Single().Expended == 1, "Format-1 reader required the optional index.");
        await using var reopened = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Character);
        using (var db = SqliteRuntime.Open(path, true))
            check(SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name='ix_cause_parent'") == 1, "Existing format-1 writer did not add the derived index.");
    }

    private static async Task PipelineAsync(LedgerSession s, CaptureEnvelope oversized, Action<bool, string> check)
    {
        var emitted = new ConcurrentQueue<CaptureEnvelope>();
        long now = 0;
        await using var pipeline = new CharacterCausePipeline(e => { emitted.Enqueue(e); return AdmissionResult.Accepted; },
            clock: () => Interlocked.Read(ref now), ticksPerSecond: 1000);
        pipeline.Begin(s);
        check(pipeline.AddQuantity(Q(s)) && pipeline.AddLog(Log(s)), "Background cause queue rejected a valid context.");
        await UntilAsync(() => pipeline.Status.Matching.Quantities == 1 && pipeline.Status.Matching.Logs == 1);
        check(emitted.IsEmpty, "Background worker ignored settlement clock.");
        Interlocked.Exchange(ref now, 3000); await UntilAsync(() => emitted.Count == 1);
        check(emitted.Single().Flows[0].Cause == FlowCause.ItemUse, "Background worker failed to emit the matched interpretation.");
        pipeline.AddQuantity(Q(s, 2, 5000)); pipeline.AddLog(Log(s, 2, mono: 5100));
        await UntilAsync(() => pipeline.Status.Matching.Quantities == 1);
        pipeline.Invalidate(); Interlocked.Exchange(ref now, 8000);
        await UntilAsync(() => pipeline.Status.Matching.Quantities == 0);
        check(emitted.Count == 1, "Independent context invalidation emitted stale candidates.");
        var other = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 7101)); pipeline.Begin(other);
        check(!pipeline.AddQuantity(Q(s)) && !pipeline.AddLog(Log(s)), "Old-session input crossed background transition.");
        pipeline.Begin(s);
        check(!pipeline.AddQuantity(oversized) && pipeline.Status.Dropped > 0, "Background input byte budget was not enforced.");
        pipeline.AddQuantity(Q(s, 3, 10000)); pipeline.AddLog(Log(s, 3, mono: 10100));
        await UntilAsync(() => pipeline.Status.Matching.Quantities == 1);
        await pipeline.DisposeAsync(); Interlocked.Exchange(ref now, 20000);
        check(!pipeline.AddLog(Log(s, 4)) && emitted.Count == 1 && pipeline.Status.Queued == 0, "Disposed cause worker accepted or emitted input.");
        await using var failures = new CharacterCausePipeline(_ => AdmissionResult.QueueFull, clock: () => 3000, ticksPerSecond: 1000);
        failures.Begin(s); failures.AddQuantity(Q(s)); failures.AddLog(Log(s));
        await UntilAsync(() => failures.Status.Dropped > 0);
        check(failures.Status.Error is null, "Non-blocking writer admission failure killed cause processing.");
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private static async Task CauseQueueAsync(string root, LedgerSession s, Action<bool, string> check)
    {
        await using var writer = await LedgerWorkspace.OpenAsync(Path.Combine(root, "ledger.db"), s, LedgerPurpose.Character, new(QueueBytes: 4096));
        var baseline = Q(s) with { Updates = [new(Domain(), 1, true, true, [new(Item, "item", false, null, 10)])] };
        check(writer.TryEnqueue(baseline) == AdmissionResult.Accepted, "Small queue baseline setup failed."); await writer.FlushAsync();
        check(writer.TryEnqueue(Raw(s, Log(s))) == AdmissionResult.QueueFull && writer.Status.GapCount == 0, "Lost cause evidence invalidated intact quantity coverage.");
        check((await new LedgerReader(writer.DatabasePath, Character, LedgerPurpose.Character).DashboardAsync(All)).Holdings.Single().Coverage == DomainCoverage.LastKnown,
            "Cause-only rejection created a false quantity gap.");
    }
}
