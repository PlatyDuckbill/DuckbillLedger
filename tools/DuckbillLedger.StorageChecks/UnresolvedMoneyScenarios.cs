using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class UnresolvedMoneyScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9954);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        var range = new HistoryRange(at.AddMinutes(-1), at.AddHours(1));
        var path = Path.Combine(root, "unresolved-money", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        long seq = 0, balance = 10_000;
        void Enqueue(CaptureEnvelope value)
        { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Unresolved money fixture admission failed."); }
        CaptureEnvelope Quantity(DateTimeOffset time, long? before, long after) => new(character,
            new(session.Id, CharacterInventoryProjector.Source, ++seq), time, seq * 10_000, "offline", "synthetic unresolved quantity",
            [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, after)])], before is { } b && b != after
                ? [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - b), Confidence.Unclassified, true,
                    "synthetic raw quantity", IsOutflow: after < b)] : []);
        async Task Resolve(CaptureEnvelope q, int amount)
        {
            var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++seq), Guid.NewGuid(), 2246,
                CauseActor.Local, gil, amount, 0, q.ObservedAt, q.MonotonicTicks);
            var matcher = new CharacterCauseMatcher(1000); matcher.Begin(session); matcher.AddQuantity(q); matcher.AddLog(log);
            var receipt = matcher.Advance(q.MonotonicTicks + 2000).Single() with { Id = new(session.Id, CauseLogContracts.FlowSource, ++seq) };
            Enqueue(new(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []));
            Enqueue(receipt); await writer.FlushAsync();
        }
        Enqueue(Quantity(at.AddMinutes(-1), null, balance));
        var plus = Quantity(at, balance, balance + 12000); balance += 12000; Enqueue(plus);
        var minus = Quantity(at.AddSeconds(1), balance, balance - 300); balance -= 300; Enqueue(minus);
        await writer.FlushAsync();
        var before = await reader.MoneyFlowAsync(range); var filter = before.UnresolvedHistory();
        check(filter.UnresolvedMoneyOnly && filter.ItemId == 1 && filter.Domain == wallet.ToString() && filter.Cause is null,
            "Unresolved navigation failed to bind exact body wallet/unit with no inferred cause.");
        check((await reader.HistoryAsync(filter)).Items.Length == 2 && (await reader.ActivitiesAsync(filter)).Items.Length == 2 &&
            before.UnresolvedIn == 12000 && before.UnresolvedOut == 300, "Initial unresolved quantity list disagreed with dashboard amounts.");
        await Resolve(plus, 12000);
        var current = await reader.MoneyFlowAsync(range);
        var originalReview=await reader.UnresolvedGilAsync(filter,before.Fence,before.Dataset,before.Revision);
        var currentReview=await reader.UnresolvedGilAsync(filter,current.Fence,current.Dataset,current.Revision);
        check(originalReview.Total==new UnresolvedGil(12000,300)&&originalReview.Records==2&&currentReview.Total==new UnresolvedGil(0,300)&&
            currentReview.LargestIncreases.IsEmpty&&currentReview.Records==1,"Ranked unresolved originals ignored a late cause or the selected cutoff.");
        var raw = await reader.HistoryAsync(filter); var grouped = await reader.ActivitiesAsync(filter);
        check(raw.Items.Length == 1 && raw.Items[0].Id == minus.Id && grouped.Items.Length == 1 && grouped.Items[0].Amounts.Single().Change == -300 &&
            current.UnresolvedIn == 0 && current.UnresolvedOut == 300, "Accepted cause left its original Unknown in unresolved-only history.");
        // Compare against the generic cause filter. A dashboard source now explicitly
        // selects only income/expense legs and cannot stand in for this broader query.
        var unspecified = await reader.HistoryAsync(new(range, 1, wallet.ToString(), Cause: FlowCause.Unspecified));
        check(unspecified.Items.Any(row => row.Id == plus.Id) && !raw.Items.Any(row => row.Id == plus.Id),
            "Dedicated unresolved selection accidentally became generic Cause.Unspecified.");
        var frozen = await reader.HistoryAsync(filter, fence: before.Fence, dataset: before.Dataset, revision: before.Revision);
        check(frozen.Items.Length == 2 && frozen.Items.Any(row => row.Id == plus.Id), "Frozen unresolved page used a future accepted cause.");
        var full = await reader.HistoryAsync(current.History());
        check(full.Items.Any(row => row.Id == plus.Id) && full.Items.Any(row => row.Id.Source == CauseLogContracts.FlowSource),
            "Filtering unresolved rows deleted original/accepted records.");
        var reference = new CaptureEnvelope(character, new(session.Id, "unresolved-legacy", ++seq), at.AddSeconds(2), seq,
            "offline", "synthetic legacy mixed record", [], [
                new(wallet, gil, "Gil", true, FlowKind.Unknown, 7, Confidence.Unclassified, true, "unknown leg"),
                new(wallet, gil, "Gil", true, FlowKind.Acquisition, 999, Confidence.Confirmed, true, "other accepted leg", Cause: FlowCause.NpcSale)]);
        Enqueue(reference);
        void Other(AssetKey asset, LedgerDomain domain, bool currency, bool verified)
        { Enqueue(new(character, new(session.Id, "unresolved-other", ++seq), at, seq, "offline", "synthetic excluded evidence", [],
            [new(domain, asset, "other", currency, FlowKind.Unknown, 5000, Confidence.Unclassified, verified, "synthetic")])); }
        Other(gil, wallet, false, true); Other(gil, wallet, true, false);
        Other(new(AssetNamespace.Item, 2), wallet, true, true); Other(gil, new("retainer", 99, 2000), true, true);
        await writer.FlushAsync();
        current = await reader.MoneyFlowAsync(range);
        check(current.UnresolvedIn == 7 && current.UnresolvedOut == 300 && (await reader.HistoryAsync(filter)).Items.Length == 2,
            "Unresolved selection mixed another currency/owner, false currency or rejected evidence.");
        var mixedReview=await reader.UnresolvedGilAsync(filter,current.Fence,current.Dataset,current.Revision);
        check(mixedReview.Total==new UnresolvedGil(7,300)&&mixedReview.LargestIncreases.Single().Amount==new UnresolvedGil(7,0)&&
            (await reader.HistoryAsync(filter)).Items.Single(r=>r.Id==reference.Id).UnresolvedAmount==new UnresolvedGil(7,0)&&
            (await reader.ActivitiesAsync(filter)).Items.Single(r=>r.RootCommit==mixedReview.LargestIncreases[0].Commit).UnresolvedAmount==new UnresolvedGil(7,0),
            "Another unit, verified known source or rejected leg leaked into ranking or row contribution.");
        var dashboard = await reader.DashboardAsync(filter);
        var statistics = await reader.StatisticsAsync(filter, StatisticsPeriod.Month, TimeZoneInfo.Utc);
        check(dashboard.Totals.All(row => row.Acquired == 0 && row.Expended == 0) &&
            statistics.Rows.Sum(row => row.Confirmed.Acquired + row.Estimated.Acquired + row.Confirmed.Expended + row.Estimated.Expended) == 0 &&
            statistics.Rows.Sum(row => row.UnresolvedLegs) == 2, "Mixed legacy record leaked accepted leg totals into unresolved-only statistics.");
        var browser = new LedgerBrowser(); browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        browser.Refresh(new(range), false); await browser.PendingOperation;
        var snapshot = browser.State.MoneyFlow!;
        var late = Quantity(at.AddSeconds(2), balance, balance + 75); balance += 75; Enqueue(late); await writer.FlushAsync();
        browser.OpenUnresolvedMoneyHistory(snapshot); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter == filter && browser.State.Page!.Fence == snapshot.Fence &&
            browser.State.Rows.Length == 2 && !browser.State.Rows.Any(row => row.Id == late.Id), "Actual unresolved button lost captured fence or selected another filter.");
        check(browser.State.Activities.Length == 2 && browser.State.Dashboard!.Totals.All(row => row.Acquired == 0 && row.Expended == 0),
            "Actual unresolved navigation retained unfiltered financial totals.");
        browser.OpenMoneyHistory(snapshot, FlowCause.RouletteBonus); await browser.PendingOperation;
        check(browser.State.Error is null && !browser.State.Filter.UnresolvedMoneyOnly && browser.State.Filter.Cause == FlowCause.RouletteBonus &&
            browser.State.Activities.Single().Cause == FlowCause.RouletteBonus, "Known source navigation retained hidden unresolved-only condition.");
        browser.Refresh(new(range), false); await browser.PendingOperation;
        browser.OpenUnresolvedMoneyHistory(snapshot); await browser.PendingOperation;
        check(browser.State.Error is not null && !browser.State.Filter.UnresolvedMoneyOnly, "Stale unresolved summary button changed a replacement snapshot.");
        var bulk = new List<CaptureEnvelope>();
        for (var i = 0; i < 240; i++)
        { var value = Quantity(at.AddMinutes(2), balance, balance + 1); balance++; bulk.Add(value); Enqueue(value); }
        await writer.FlushAsync();
        var first = await reader.HistoryAsync(filter, pageSize: 37);
        var initialGrouped = await reader.ActivitiesAsync(filter, pageSize: 31, fence: first.Fence, dataset: first.Dataset, revision: first.Revision);
        await Resolve(bulk[^1], 1);
        var ids = new HashSet<ObservationId>(); var page = first; var pageCount = 0;
        while (true)
        {
            if (++pageCount > 20) throw new InvalidOperationException("Unbounded unresolved raw pages.");
            check(page.Items.All(row => ids.Add(row.Id)), "Unresolved raw paging duplicated a timestamp/commit tie.");
            if (page.Next is null) break;
            page = await reader.HistoryAsync(filter, 37, page.Next, first.Fence, first.Dataset, first.Revision);
        }
        var groups = new HashSet<long>(); var ap = initialGrouped; var groupPages = 0;
        while (true)
        {
            if (++groupPages > 20) throw new InvalidOperationException("Unbounded unresolved grouped pages.");
            check(ap.Items.All(row => groups.Add(row.RootCommit)), "Unresolved grouped paging duplicated timestamp/commit ties.");
            if (ap.Next is null) break;
            ap = await reader.ActivitiesAsync(filter, 31, ap.Next, first.Fence, first.Dataset, first.Revision);
        }
        check(ids.Count == 243 && groups.Count == 243 && ids.Contains(bulk[^1].Id) && pageCount > 1 && groupPages > 1,
            "Frozen unresolved pagination lost old unresolved rows or truncated ordinary page bounds.");
        var refreshed = await reader.MoneyFlowAsync(range);
        var now = await reader.HistoryAsync(filter, pageSize: 200);
        var frozenReview=await reader.UnresolvedGilAsync(filter,first.Fence,first.Dataset,first.Revision);
        var laterReview=await reader.UnresolvedGilAsync(filter,refreshed.Fence,refreshed.Dataset,refreshed.Revision);
        check(frozenReview.Total==new UnresolvedGil(322,300)&&frozenReview.Records==243&&laterReview.Records==242&&
            laterReview.Total==new UnresolvedGil(321,300)&&frozenReview.LargestIncreases.Length==10&&
            frozenReview.LargestIncreases.Any(r=>r.Commit==first.Items[0].Commit)&&laterReview.LargestIncreases.All(r=>r.Commit!=first.Items[0].Commit),
            "Ranked unresolved originals only covered the visible page or included a later classification.");
        check(refreshed.UnresolvedIn == 321 && refreshed.UnresolvedOut == 300 && !now.Items.Any(row => row.Id == bulk[^1].Id),
            "Newly accepted late cause remained unresolved after refresh.");
        var quant = await reader.QuantityStatisticsAsync(filter, StatisticsPeriod.Month, TimeZoneInfo.Utc);
        check(quant.Rows.Sum(row => row.ObservedNet) == 14 && quant.Rows.Sum(row => row.BaselineValues) == 0,
            "Unresolved quantity statistics invented flow-only quantities or included resolved/baseline changes.");
        var destination = Path.Combine(root, "unresolved-money", "frozen-unresolved.csv");
        await LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, initialGrouped, destination);
        using (var csv = new Microsoft.VisualBasic.FileIO.TextFieldParser(destination))
        {
            csv.SetDelimiters(","); csv.HasFieldsEnclosedInQuotes = true; csv.ReadFields();
            var exported = new HashSet<long>();
            while (!csv.EndOfData) { var fields = csv.ReadFields()!; exported.Add(long.Parse(fields[3])); }
            check(exported.SetEquals(groups), "Frozen unresolved CSV exported another query or dropped later pages.");
        }
        browser.ResetFilters(); await browser.PendingOperation;
        check(!browser.State.Filter.UnresolvedMoneyOnly && browser.State.Filter.ItemId is null && browser.State.Filter.Cause is null,
            "Show all/reset left hidden unresolved selection.");
        await browser.StopAsync();
        var parity = await reader.ActivitiesAsync(filter, fence: first.Fence);
        using (var db = SqliteRuntime.Open(path, false))
        { SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_parent"); SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_log"); }
        var legacy = await reader.ActivitiesAsync(filter, fence: first.Fence);
        var legacyReview=await reader.UnresolvedGilAsync(filter,first.Fence,first.Dataset,first.Revision);
        check(legacyReview.Total==frozenReview.Total&&legacyReview.LargestDecreases.SequenceEqual(frozenReview.LargestDecreases)&&
            legacyReview.LargestIncreases.SequenceEqual(frozenReview.LargestIncreases),"Missing activity indexes changed unresolved totals or ranks.");
        using (var db = SqliteRuntime.Open(path, false))
        {
            SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_observed");
            SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_flow_domain");
        }
        var fallbackReview=await reader.UnresolvedGilAsync(filter,first.Fence,first.Dataset,first.Revision);
        check(fallbackReview.Total==frozenReview.Total&&fallbackReview.Records==frozenReview.Records&&
            fallbackReview.LargestIncreases.SequenceEqual(frozenReview.LargestIncreases)&&
            fallbackReview.LargestDecreases.SequenceEqual(frozenReview.LargestDecreases),
            "Missing date and flow domain indexes changed the review.");
        check(legacy.Items.Select(row => row.RootCommit).SequenceEqual(parity.Items.Select(row => row.RootCommit)),
            "Unresolved history required optional indexes or changed legacy results.");
        foreach (var invalid in new[] { filter with { ItemId = 2 }, filter with { Domain = null },
            filter with { Domain = new LedgerDomain("character", character.ContentId, 0).ToString() },
            filter with { Domain = new LedgerDomain("retainer", 99, 2000).ToString() }, filter with { Cause = FlowCause.Unspecified } })
        {
            try { await reader.HistoryAsync(invalid); check(false, "Invalid unresolved money scope accepted."); }
            catch (ArgumentException) { check(true, "Invalid unresolved money scope rejected."); }
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await reader.HistoryAsync(filter, cancellationToken: cancelled.Token); check(false, "Cancelled unresolved read completed."); }
        catch (OperationCanceledException) { check(true, "Cancelled unresolved read stopped."); }
        await File.WriteAllTextAsync(Path.Combine(root, "unresolved-money", "summary.json"), JsonSerializer.Serialize(new
        { Synthetic = true, Before = before, After = refreshed, FrozenRawRecords = ids.Count, FrozenGroups = groups.Count,
            Scope = "Offline verified quantities,late cause proof,history/controller/CSV;not game or visual verification." }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
