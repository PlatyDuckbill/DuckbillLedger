using System.Collections.Immutable;
using System.Text.Json;
using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ActivityScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 0xf800000000000001);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 12042), Other = new(AssetNamespace.Item, 4220), Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-5);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private static LedgerDomain D(int n) => new("character", Character.ContentId, n);
    private static CaptureEnvelope Q(LedgerSession s, long sequence, long mono, params DomainUpdate[] updates) =>
        new(Character, new(s.Id, CharacterInventoryProjector.Source, sequence), At.AddMilliseconds(mono), mono, "current-view", "offline activity test", [.. updates], []);
    private static CauseLog Log(LedgerSession s, long seq, long mono, uint id = 535, long gil = 0) =>
        new(new(s.Id, CauseLogContracts.LogSource, seq), Guid.NewGuid(), id, id == 1688 ? CauseActor.Unknown : CauseActor.Local, Item, 1, gil, At.AddMilliseconds(mono), mono);
    private static CaptureEnvelope Raw(LedgerSession s, CauseLog log) =>
        new(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
    private static CaptureEnvelope Classify(LedgerSession s, CaptureEnvelope q, CauseLog log, long sequence)
    {
        var matcher = new CharacterCauseMatcher(1000); matcher.Begin(s); matcher.AddQuantity(q); matcher.AddLog(log);
        return matcher.Advance(q.MonotonicTicks + 2000).Single() with { Id = new(s.Id, CauseLogContracts.FlowSource, sequence) };
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        Holdings(check);
        var path = Path.Combine(root, "activities", "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var baseline = Q(session, 1, 0,
            new(D(0), 1, true, true, [new(Item, "firework", false, null, 10), new(Other, "other", false, null, 0)]),
            new(D(1), 1, true, true, [new(Item, "firework", false, null, 5)]),
            new(D(2000), 1, true, true, [new(Gil, "gil", true, null, 100)]));
        var useQ = Q(session, 2, 1000, new DomainUpdate(D(0), 1, false, true, [new(Item, "firework", false, 10, 9)]));
        writer.TryEnqueue(baseline); writer.TryEnqueue(useQ); await writer.FlushAsync();
        var frozen = await reader.ActivitiesAsync(All, 1);
        check(frozen.Items.Single().RootCommit == 2 && frozen.Items[0].EvidenceCount == 1 && frozen.Next is not null, "Initial activity page/quantity-only root failed.");
        var useLog = Log(session, 1, 1100); var use = Classify(session, useQ, useLog, 1);
        use = use with { Flows = [use.Flows[0] with { Name = "later cause label" }] };
        writer.TryEnqueue(Raw(session, useLog)); writer.TryEnqueue(use); await writer.FlushAsync();
        var oldPage = await reader.ActivitiesAsync(All, 1, frozen.Next, frozen.Fence, frozen.Dataset, frozen.Revision);
        check(oldPage.Items.Single().RootCommit == 1 && oldPage.Next is null, "Late classification changed a frozen cursor/root set.");
        var oldDetail = await reader.ActivityDetailAsync(2, frozen.Fence, frozen.Dataset, frozen.Revision);
        check(oldDetail.Records.Length == 1, "Late cause leaked into frozen details.");
        var page = await reader.ActivitiesAsync(All);
        var grouped = page.Items.Single(r => r.RootCommit == 2);
        check(page.Items.Length == 2 && grouped.EvidenceCount == 3 && grouped.Cause == FlowCause.ItemUse && grouped.Confidence == Confidence.Confirmed,
            "Quantity/log/cause did not become one explicit-link activity.");
        check(grouped.Amounts.Single().Change == -1 && !grouped.HasAdditionalChanges && !grouped.HasGap, "Grouped use lost its quantity or coverage status.");
        check(grouped.Amounts.Single() is { Name: "firework", IsCurrency: false, FromQuantity: true, LabelsComplete: true },
            "Later automatic cause presentation replaced the original quantity name/unit.");
        var detail = await reader.ActivityDetailAsync(grouped.RootCommit, page.Fence, page.Dataset, page.Revision);
        check(detail.Records.Length == 3 && detail.Records.Select(r => r.Item.Id).ToHashSet().SetEquals([useQ.Id, useLog.Id, use.Id]), "Activity lost original evidence records.");
        check((await reader.HistoryAsync(All)).Items.Length == 4 && detail.Records.Single(r => r.Item.Id == use.Id).FlowVerified.Single(), "Grouping rewrote raw history or proof.");
        await ActivityExportScenarios.VerifyLinkedAsync(reader, All, page, frozen, Path.Combine(root, "linked-export"), check);
        check((await reader.ActivitiesAsync(All with { Confidence = Confidence.Confirmed })).Items.Single().RootCommit == grouped.RootCommit,
            "Confidence filter used raw unclassified parent instead of grouped classification.");
        check((await reader.ActivitiesAsync(All with { Domain = D(1).ToString(), Confidence = Confidence.Confirmed })).Items.IsEmpty,
            "Unchanged location matched a grouped transaction.");
        var boundary = new HistoryFilter(new(At.AddSeconds(1), At.AddSeconds(1).AddTicks(1)));
        var period = await reader.ActivitiesAsync(boundary);
        check(period.Items.Single().EvidenceCount == 3 && (await reader.ActivitiesAsync(new(new(At.AddSeconds(1).AddTicks(-1), At.AddSeconds(1))))).Items.IsEmpty,
            "Grouped period boundary or out-of-period evidence context failed.");
        var saleQ = Q(session, 3, 10000,
            new(D(0), 1, false, true, [new(Item, "firework", false, 9, 8)]),
            new(D(2000), 1, false, true, [new(Gil, "gil", true, 100, 117)]));
        var saleLog = Log(session, 2, 10100, 1688, 17); var sale = Classify(session, saleQ, saleLog, 2);
        writer.TryEnqueue(saleQ); writer.TryEnqueue(Raw(session, saleLog)); writer.TryEnqueue(sale); await writer.FlushAsync();
        var salePage = await reader.ActivitiesAsync(All with { ItemId = 1 });
        var saleRow = salePage.Items.Single(r => r.Cause == FlowCause.NpcSale);
        check(saleRow.Amounts.Length == 2 && saleRow.Amounts.Single(a => a.Asset == Gil).Change == 17 && saleRow.Amounts.Single(a => a.Asset == Item).Change == -1,
            "Item-filtered sale lost its full paired changes.");
        check((await reader.ActivitiesAsync(All with { Domain = D(2000).ToString(), Confidence = Confidence.Estimated })).Items.Single().RootCommit == saleRow.RootCommit,
            "Grouped location/estimated filter failed.");
        var mixedQ = Q(session, 4, 20000, new DomainUpdate(D(0), 1, false, true,
            [new(Item, "firework", false, 8, 7), new(Other, "other", false, 0, 1)]));
        var mixedLog = Log(session, 4, 20100);
        writer.TryEnqueue(mixedQ); writer.TryEnqueue(Raw(session, mixedLog)); writer.TryEnqueue(Classify(session, mixedQ, mixedLog, 3)); await writer.FlushAsync();
        var mixed = (await reader.ActivitiesAsync(All)).Items.Single(a => a.ObservedAt == mixedQ.ObservedAt);
        check(mixed.HasAdditionalChanges && mixed.Cause == FlowCause.ItemUse && mixed.Amounts.Length == 2,
            "A matched use concealed additional unclassified changes in the same snapshot.");
        var unpaired = Log(session, 3, 30000);
        var sameTime = new CaptureEnvelope(Character, new(session.Id, "unrelated", 1), useQ.ObservedAt, useQ.MonotonicTicks,
            "offline", "same time is not a link", [], []);
        var bad = use with { Id = new(session.Id, CauseLogContracts.FlowSource, 100), Flows = [use.Flows[0] with { CauseObservation = "missing" }] };
        writer.TryEnqueue(Raw(session, unpaired)); writer.TryEnqueue(sameTime); writer.TryEnqueue(bad); await writer.FlushAsync();
        page = await reader.ActivitiesAsync(All);
        await IndexParityAsync(path, reader, page, check);
        check(page.Items.Length == 7 && page.Items.Count(a => a.Kind == "Evidence") == 1 && page.Items.Any(a => a.HasGap),
            "Orphan log, failed classification or unrelated same-time record was hidden/merged.");
        check((await reader.ActivitiesAsync(All with { GapsOnly = true })).Items.Single().HasGap, "Failed classification disappeared from the gaps filter.");
        var gap = (await reader.ActivitiesAsync(All with { GapsOnly = true })).Items.Single();
        check((await reader.ActivitiesAsync(All with { GapsOnly = true, Confidence = gap.Confidence })).Items.Single().RootCommit == gap.RootCommit,
            "Combined gap/confidence candidate selection omitted the matching gap root.");
        var read = new List<long>(); ActivityPage? part = null;
        do
        {
            part = await reader.ActivitiesAsync(All, 1, part?.Next, page.Fence, page.Dataset, page.Revision);
            read.AddRange(part.Items.Select(r => r.RootCommit));
        } while (part.Next is not null);
        check(read.Count == read.Distinct().Count() && read.SequenceEqual(page.Items.Select(r => r.RootCommit)), "Grouped keyset pagination missed/duplicated equal timestamps.");
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.ViewError is null && browser.State.Activities.Length == 7 && browser.State.AssetTotals.Single(t => t.Asset == Item).KnownQuantity == 12,
            "Saved grouped history and holding totals did not reach browser state.");
        browser.ExpandActivity(grouped.RootCommit); await browser.PendingOperation;
        check(browser.State.ActivityDetail?.Records.Length == 3, "Browser activity expansion did not load original evidence.");
        browser.Refresh(All with { ItemId = 1 }); await browser.PendingOperation;
        check(browser.State.ActivityDetail is null && browser.State.Activities.Any(a => a.Cause == FlowCause.NpcSale), "Refresh retained stale grouped details or lost full sale.");
        await browser.StopAsync();
        await writer.DisposeAsync();
        var nextSession = new LedgerSession(Guid.NewGuid(), Character);
        await using (var next = await LedgerWorkspace.OpenAsync(path, nextSession, LedgerPurpose.Character))
        {
            var newLog = Log(nextSession, 1, 40100);
            next.TryEnqueue(Raw(nextSession, newLog));
            next.TryEnqueue(use with { Id = new(nextSession.Id, CauseLogContracts.FlowSource, 1),
                Flows = [use.Flows[0] with { CauseObservation = newLog.Id.ToString(), ReceiptId = newLog.Receipt }] });
            await next.FlushAsync();
            var nextPage = await reader.ActivitiesAsync(All);
            check(nextPage.Items.Single(r => r.RootCommit == grouped.RootCommit).EvidenceCount == 3 && nextPage.Items.Length == 9,
                "Foreign-session classification was merged with an old transaction.");
            check(LedgerViews.Holdings(await reader.DashboardAsync(All)).All(t => t.KnownQuantity is null && t.Incomplete),
                "New session without a baseline retained apparently current totals.");
        }
        page = await reader.ActivitiesAsync(All);
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "DROP INDEX ix_cause_parent; DROP INDEX IF EXISTS ix_cause_log");
        check((await reader.ActivitiesAsync(All)).Items.Select(r => r.RootCommit).SequenceEqual(page.Items.Select(r => r.RootCommit)), "Read-only legacy DB without optional indexes changed groups.");
        using (var db = SqliteRuntime.Open(path, true)) check(SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN('ix_cause_parent','ix_cause_log')") == 0,
            "Grouped read mutated a legacy DB.");
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "UPDATE Metadata SET revision=$r", ("$r", Guid.NewGuid().ToString("N")));
        var stale = false;
        try { await reader.ActivityDetailAsync(grouped.RootCommit, page.Fence, page.Dataset, page.Revision); } catch (InvalidOperationException) { stale = true; }
        check(stale, "Old grouped details survived a replacement revision.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); var cancel = false;
        try { await reader.ActivitiesAsync(All, cancellationToken: cancelled.Token); } catch (OperationCanceledException) { cancel = true; }
        check(cancel, "Grouped query ignored cancellation.");
        await BenchmarkAsync(root, check);
        await HistoryWindowScenarios.RunAsync(Path.Combine(root, "activity-benchmark", "ledger.db"), Character, check);
        await FilterCandidateScenarios.RunAsync(Path.Combine(root, "activity-benchmark", "ledger.db"), Character, check);
        Console.WriteLine("Linked activity pagination/evidence and scoped holding totals checks passed.");
    }

    private static async Task IndexParityAsync(string path, LedgerReader reader, ActivityPage snapshot, Action<bool, string> check)
    {
        var filters = new[] { All, All with { ItemId = Item.Id }, All with { ItemId = Gil.Id }, All with { Domain = D(0).ToString() },
            All with { Domain = D(2000).ToString(), Confidence = Confidence.Estimated }, All with { Confidence = Confidence.Confirmed },
            All with { Confidence = Confidence.Unclassified }, All with { GapsOnly = true },
            All with { Domain = D(1).ToString(), Confidence = Confidence.Confirmed },
            new HistoryFilter(new(At.AddSeconds(1), At.AddSeconds(1).AddTicks(1))) };
        var expected = new List<string>();
        foreach (var filter in filters) expected.Add(JsonSerializer.Serialize((await reader.ActivitiesAsync(filter, fence: snapshot.Fence, dataset: snapshot.Dataset, revision: snapshot.Revision)).Items));
        var details = new Dictionary<long, string>();
        foreach (var row in snapshot.Items) details[row.RootCommit] = JsonSerializer.Serialize(await reader.ActivityDetailAsync(row.RootCommit, snapshot.Fence, snapshot.Dataset, snapshot.Revision));
        foreach (var drop in new[] { "DROP INDEX ix_cause_log", "DROP INDEX ix_cause_parent" })
        {
            using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, drop);
            for (var i = 0; i < filters.Length; i++)
                check(JsonSerializer.Serialize((await reader.ActivitiesAsync(filters[i], fence: snapshot.Fence, dataset: snapshot.Dataset, revision: snapshot.Revision)).Items) == expected[i],
                    "Indexed/partial/legacy grouped filter results differ: " + i);
            foreach (var row in snapshot.Items)
                check(JsonSerializer.Serialize(await reader.ActivityDetailAsync(row.RootCommit, snapshot.Fence, snapshot.Dataset, snapshot.Revision)) == details[row.RootCommit],
                    "Optional indexes changed original grouped evidence.");
        }
        using (var db = SqliteRuntime.Open(path, false))
        {
            var count = SqliteRuntime.Long(db, "SELECT count(*) FROM Observations");
            LedgerSchema.Initialize(db, Character, LedgerPurpose.Character, existed: true);
            check(SqliteRuntime.Long(db, "PRAGMA user_version") == 1 && LedgerReader.Revision(db) == snapshot.Revision &&
                SqliteRuntime.Long(db, "SELECT count(*) FROM Observations") == count &&
                SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN('ix_cause_parent','ix_cause_log')") == 2,
                "Writer optional-index upgrade changed schema version, revision or original history.");
        }
    }

    private static void Holdings(Action<bool, string> check)
    {
        DashboardSnapshot Dashboard(ImmutableArray<Holding> holdings, ImmutableArray<CoverageItem> coverage) =>
            new(Guid.NewGuid(), Guid.NewGuid(), 1, [], holdings, [], coverage, 0, 0, "test", At, true);
        Holding H(AssetKey asset, int domain, long qty, DomainCoverage state = DomainCoverage.LastKnown) => new(D(domain), asset, "item", false, qty, At, 1, state);
        var all = ImmutableArray.Create(new CoverageItem(D(0), DomainCoverage.LastKnown, "ok", 1), new CoverageItem(D(1), DomainCoverage.LastKnown, "ok", 1));
        var result = LedgerViews.Holdings(Dashboard([H(Item, 0, 4), H(Item, 1, 7)], all)).Single();
        check(result.KnownQuantity == 11 && result.Locations.Length == 2 && !result.Incomplete, "Same asset did not sum its observed locations.");
        result = LedgerViews.Holdings(Dashboard([H(Item, 0, 0)], all)).Single();
        check(result.KnownQuantity == 0, "Known zero became unknown.");
        result = LedgerViews.Holdings(Dashboard([H(Item, 0, 400, DomainCoverage.Unverified)], [new(D(0), DomainCoverage.Unverified, "unknown", 1)])).Single();
        check(result.KnownQuantity is null && result.Incomplete && result.Locations.Single().Quantity == 400, "Unverified last value became a balance/zero or was lost.");
        result = LedgerViews.Holdings(Dashboard([H(Item, 0, 4), H(Item, 1, 7, DomainCoverage.Gap)], all.SetItem(1, new(D(1), DomainCoverage.Gap, "gap", 1)))).Single();
        check(result.KnownQuantity == 4 && result.Incomplete && result.Locations.Length == 2, "Gapped value entered known totals.");
        result = LedgerViews.Holdings(Dashboard([H(Item, 0, 4)], all.Add(new(D(2), DomainCoverage.Gap, "empty but now unknown", 1)))).Single();
        check(result.Incomplete, "A gapped location without an asset row appeared complete.");
        var variants = new[] { Item, new AssetKey(AssetNamespace.Item, Item.Id, true), new AssetKey(AssetNamespace.Item, Item.Id, false, true, 120), new AssetKey(AssetNamespace.EventItem, Item.Id) };
        check(LedgerViews.Holdings(Dashboard(variants.Select((a, i) => H(a, 0, i)).ToImmutableArray(), all)).Length == 4, "Namespaced/quality/collectability totals were merged.");
        check(LedgerViews.Holdings(Dashboard([], [])).IsEmpty, "Unobserved inventory manufactured zero rows.");
        var overflow = false;
        try { LedgerViews.Holdings(Dashboard([H(Item, 0, long.MaxValue), H(Item, 1, 1)], all)); } catch (OverflowException) { overflow = true; }
        check(overflow, "Holding total overflow wrapped silently.");
    }

    internal static async Task BenchmarkAsync(string root, Action<bool, string> check, int count = 10000)
    {
        if (count is < 400 or > 100000) throw new ArgumentOutOfRangeException(nameof(count));
        var path = Path.Combine(root, "activity-benchmark", "ledger.db");
        var s = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline);
        writer.TryEnqueue(Q(s, 1, 0, new DomainUpdate(D(0), 1, true, true, [new(Item, "synthetic", false, null, count)])));
        for (var i = 1; i <= count; i++)
        {
            var q = Q(s, i + 1, i * 4000L, new DomainUpdate(D(0), 1, false, true, [new(Item, "synthetic", false, count - i + 1, count - i)]));
            var log = Log(s, i, i * 4000L + 100);
            foreach (var e in new[] { q, Raw(s, log), Classify(s, q, log, i) })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Activity benchmark input rejected.");
            if (writer.Status.PendingBytes > 8 * 1024 * 1024) await writer.FlushAsync();
        }
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
        var filter = new HistoryFilter(new(DateTimeOffset.UnixEpoch, At.AddMilliseconds(count * 4000L).AddDays(1)));
        var page = await reader.ActivitiesAsync(filter); var firstMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart(); var next = await reader.ActivitiesAsync(filter, cursor: page.Next, fence: page.Fence, dataset: page.Dataset, revision: page.Revision);
        var nextMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart(); var detail = await reader.ActivityDetailAsync(page.Items[0].RootCommit, page.Fence, page.Dataset, page.Revision);
        var detailMs = timer.Elapsed.TotalMilliseconds;
        using (var db = SqliteRuntime.Open(path, true))
        {
            var query = LedgerReader.ActivityQuery(db);
            var plans = new List<string>();
            foreach (var sql in new[] { $"{query.Cte} SELECT o.commit_id FROM Observations o WHERE o.observed>=$from AND o.observed<$to AND o.commit_id<=$fence AND ({query.Root}) ORDER BY o.observed DESC,o.commit_id DESC LIMIT 201", LedgerReader.ActivityMembersSql(db) })
            {
                using var command = SqliteRuntime.Command(db, "EXPLAIN QUERY PLAN " + sql, ("$from", filter.Range.FromUtc.UtcTicks), ("$to", filter.Range.ToUtc.UtcTicks),
                    ("$fence", page.Fence), ("$roots", JsonSerializer.Serialize(page.Items.Select(r => r.RootCommit))));
                using var rows = command.ExecuteReader(); while (rows.Read()) plans.Add(rows.GetString(3));
            }
            check(plans.Any(p => p.Contains("SEARCH d USING INDEX ix_cause_log (<expr>=", StringComparison.Ordinal)) &&
                plans.Any(p => p.Contains("SEARCH d USING INDEX ix_cause_parent (<expr>=", StringComparison.Ordinal)) && !plans.Any(p => p.StartsWith("SCAN d", StringComparison.Ordinal)),
                "Linked lookup plan regressed to per-row history/index scans.");
            await File.WriteAllLinesAsync(Path.Combine(root, "activity-query-plan.txt"), plans);
        }
        check(page.Items.Length == 200 && next.Items.Length == 200 && page.Items.All(r => r.EvidenceCount == 3) && detail.Records.Length == 3,
            "Representative linked-history query returned raw fragments instead of activities.");
        check(!page.Items.Select(r => r.RootCommit).Intersect(next.Items.Select(r => r.RootCommit)).Any() && writer.Status.Rejected == 0,
            "Representative grouped pages overlapped or dropped admitted input.");
        await File.WriteAllTextAsync(Path.Combine(root, "activity-benchmark.json"), JsonSerializer.Serialize(new
        { Activities = count, Observations = writer.Status.Completed, First200Ms = firstMs, Next200Ms = nextMs, EvidenceDetailMs = detailMs,
            ManagedMemoryDeltaBytes = GC.GetTotalMemory(true) - memory, WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
            Scope = "Synthetic linked history on the query worker; not game performance" }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
