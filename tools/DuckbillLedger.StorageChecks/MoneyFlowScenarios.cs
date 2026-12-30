using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyFlowScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9950);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        var range = new HistoryRange(at.AddMinutes(-1), at.AddMinutes(60));
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var path = Path.Combine(root, "money-flow", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        long sequence = 0, balance = 100_000;
        CaptureEnvelope Quantity(long? before, long after, DateTimeOffset time) => new(character,
            new(session.Id, CharacterInventoryProjector.Source, ++sequence), time, sequence * 1000,
            "offline-money/v1", "synthetic money fixture",
            [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, after)])],
            before is { } b ? [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - b), Confidence.Unclassified,
                true, "synthetic raw quantity", IsOutflow: after < b)] : []);
        void Enqueue(CaptureEnvelope value)
        { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Money fixture admission failed."); }
        Enqueue(Quantity(null, balance, at));
        var causes = new (uint Log, FlowCause Cause)[] { (2246, FlowCause.RouletteBonus), (2244, FlowCause.AdventurerBonus),
            (2163, FlowCause.FirstTimeBonus), (1258, FlowCause.GilObtained), (1605, FlowCause.GilObtained), (1798, FlowCause.GilObtained) };
        var originals = new List<(CaptureEnvelope Quantity, CaptureEnvelope Receipt, CauseLog Log)>();
        long expected = 0;
        foreach (var (id, cause) in causes)
        {
            var amount = (int)(id + 100);
            var q = Quantity(balance, balance + amount, at.AddSeconds(sequence + 1)); balance += amount; expected += amount;
            var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++sequence), Guid.NewGuid(), id,
                CauseActor.Unknown, gil, amount, 0, q.ObservedAt, q.MonotonicTicks);
            check(CauseLogContracts.Cause(id) == cause && CauseLogContracts.Binding(id).WalletOnly &&
                CauseLogContracts.Binding(id).Quantity == (id is 2163 or 2244 or 2246 ? 1 : 0), "Money log numeric parameter contract: " + id);
            check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { Actor = CauseActor.Other }) &&
                !CauseLogContracts.IsValid(log with { Gil = 1 }) && !CauseLogContracts.IsValid(log with { Quantity = 0 }), "Money log actor/quantity/gil guards: " + id);
            check(!CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, 2) }) &&
                !CauseLogContracts.IsValid(log with { Asset = new(AssetNamespace.Item, 1, isHq: true) }) &&
                !CauseLogContracts.IsValid(log with { CounterAsset = new(AssetNamespace.Item, 2), CounterQuantity = 1 }), "Money log crossed asset/unit or counterpart: " + id);
            var matcher = new CharacterCauseMatcher(1000); matcher.Begin(session);
            check(matcher.AddQuantity(q) && matcher.AddLog(log) && matcher.Advance(q.MonotonicTicks + 1999).IsEmpty,
                "Money receipt settled before ambiguity window: " + id);
            var receipt = matcher.Advance(q.MonotonicTicks + 2000).Single() with { Id = new(session.Id, CauseLogContracts.FlowSource, ++sequence) };
            var flow = receipt.Flows.Single();
            check(flow.Cause == cause && flow.Asset == gil && flow.IsCurrency && flow.Quantity == amount &&
                flow.Kind == FlowKind.Acquisition && flow.Confidence == Confidence.Estimated && !flow.IsOutflow,
                "Money bonus became confirmed or lost unit/direction: " + id);
            matcher.Begin(session); matcher.AddLog(log); matcher.AddQuantity(q with { Updates = [new(wallet, 1, false, true,
                [new(gil, "Gil", true, balance - amount, balance + 1)])] });
            check(matcher.Advance(q.MonotonicTicks + 2000).IsEmpty, "Money log accepted a different amount: " + id);
            matcher.Begin(session); matcher.AddLog(log); matcher.AddQuantity(q with { Updates = [new(wallet with { Container = 0 }, 1, false, true,
                [new(gil, "Gil", true, balance - amount, balance)])] });
            check(matcher.Advance(q.MonotonicTicks + 2000).IsEmpty, "Money log matched bag/foreign wallet: " + id);
            matcher.Begin(session); matcher.AddLog(log); matcher.AddLog(log with { Id = log.Id with { Sequence = log.Id.Sequence + 1000 }, Receipt = Guid.NewGuid() }); matcher.AddQuantity(q);
            check(matcher.Advance(q.MonotonicTicks + 2000).IsEmpty, "Competing money notifications were arbitrarily classified: " + id);
            var raw = new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks,
                "cause-log/v1", JsonSerializer.Serialize(log), [], []);
            Enqueue(q); Enqueue(raw); Enqueue(receipt); await writer.FlushAsync();
            var history = await reader.HistoryAsync(new(range));
            var detail = await reader.DetailAsync(history.Items.Single(row => row.Id == receipt.Id).Commit);
            check(detail.FlowVerified.Single(), "Money receipt failed persisted raw proof: " + id);
            originals.Add((q, receipt, log));
        }
        var snapshot = await reader.MoneyFlowAsync(range);
        check(snapshot.LastBalance == balance && snapshot.BalanceCoverage == DomainCoverage.LastKnown && snapshot.ObservedNet == expected,
            "Money balance/applied raw net failed reconciliation.");
        check(snapshot.Income(true) == expected && snapshot.Income(false) == 0 && snapshot.Expense(true) == 0 &&
            snapshot.UnexplainedNet(true) == 0 && snapshot.UnexplainedNet(false) == expected,
            "Money estimates, confirmed-only view or classified residual failed.");
        check(snapshot.UnresolvedIn == 0 && snapshot.UnresolvedOut == 0 && snapshot.BaselineValues == 1 &&
            snapshot.Sources.Length == 4 && snapshot.Sources.Sum(row => snapshot.IncomeShare(row, true)) is > 0.999999m and < 1.000001m,
            "Raw unknown replacement/baseline or source proportions counted twice.");
        var selected = snapshot.History(FlowCause.RouletteBonus);
        var rawPage = await reader.HistoryAsync(selected, fence: snapshot.Fence);
        var grouped = await reader.ActivitiesAsync(selected, fence: snapshot.Fence);
        check(rawPage.Items.Length == 2 && grouped.Items.Length == 1 && grouped.Items[0].Cause == FlowCause.RouletteBonus,
            "Money cause drilldown failed raw-parent/accepted-receipt or grouped semantics.");
        var evidence = await reader.ActivityDetailAsync(grouped.Items[0].RootCommit, grouped.Fence, grouped.Dataset, grouped.Revision);
        check(evidence.Records.Length == 3 && evidence.Records.Any(row => row.Item.Id.Source == CauseLogContracts.LogSource),
            "Money grouped drilldown lost original numeric log evidence.");
        using (var db = SqliteRuntime.Open(path, true))
        {
            var (where, values) = LedgerReader.Where(selected, snapshot.Fence, db);
            var plan = new List<string>();
            using var command = SqliteRuntime.Command(db, $"EXPLAIN QUERY PLAN SELECT o.commit_id FROM Observations o WHERE {where} ORDER BY o.observed DESC,o.commit_id DESC LIMIT 200", values.ToArray());
            using var rows = command.ExecuteReader(); while (rows.Read()) plan.Add(rows.GetString(3));
            check(plan.Any(row => row.Contains("SEARCH ce USING INDEX ix_cause_parent", StringComparison.Ordinal)),
                "Automatic source filter did not seek accepted quantity parents.");
            check(!plan.Any(row => row.Contains("SEARCH cf USING INDEX ix_flow_item", StringComparison.Ordinal)),
                "Automatic source filter repeatedly scanned historical item legs.");
            await File.WriteAllTextAsync(Path.Combine(root, "money-flow", "source-plan.json"), JsonSerializer.Serialize(plan));
        }
        var stats = await reader.StatisticsAsync(selected, StatisticsPeriod.Month, TimeZoneInfo.Utc);
        var quantities = await reader.QuantityStatisticsAsync(selected, StatisticsPeriod.Month, TimeZoneInfo.Utc);
        check(stats.Rows.All(row => row.Cause == FlowCause.RouletteBonus) && stats.Rows.Sum(row => row.Estimated.Acquired) == 2346 &&
            quantities.Rows.Sum(row => row.ObservedNet) == 2346, "Cause selection leaked another source or lost original quantity statistics.");
        // Reused receipts with new observation IDs must never create a second financial claim.
        Enqueue(originals[0].Receipt with { Id = new(session.Id, CauseLogContracts.FlowSource, ++sequence) }); await writer.FlushAsync();
        var replay = await reader.MoneyFlowAsync(range);
        check(replay.Income(true) == expected && replay.ObservedNet == expected, "Replayed money evidence changed income or holdings.");
        // Baseline recovery is not a new income; an unexplained numeric gain remains explicit.
        writer.ReportGap(session, [wallet], "synthetic money stop"); await writer.FlushAsync();
        var gap = await reader.MoneyFlowAsync(range);
        check(gap.LastBalance == balance && gap.BalanceCoverage == DomainCoverage.Gap,
            "Money gap invented current known zero or discarded prior reference.");
        Enqueue(Quantity(null, balance + 5000, at.AddMinutes(31))); balance += 5000;
        Enqueue(Quantity(balance, balance + 77, at.AddMinutes(32))); balance += 77;
        await writer.FlushAsync();
        var changed = await reader.MoneyFlowAsync(range);
        check(changed.LastBalance == balance && changed.BaselineValues == 2 && changed.ObservedNet == expected + 77 &&
            changed.Income(true) == expected && changed.UnresolvedIn == 77 && changed.UnexplainedNet(true) == 77,
            "Recovery baseline became income or unknown gain disappeared: " + JsonSerializer.Serialize(changed));
        var frozen = await reader.MoneyFlowAsync(range, snapshot.Fence, snapshot.Dataset, snapshot.Revision);
        check(frozen.Income(true) == expected && frozen.ObservedNet == expected && frozen.LastBalance is null && frozen.BalanceCoverage is null,
            "Frozen money snapshot included later records or later mutable balance.");
        var filter = new HistoryFilter(range);
        var browser = new LedgerBrowser(); browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        browser.Refresh(filter, false); await browser.PendingOperation;
        var view = browser.State.MoneyFlow!;
        check(browser.State.Error is null && view.Range == range, "Actual browser did not prepare money snapshot.");
        browser.OpenMoneyHistory(view, FlowCause.RouletteBonus); await browser.PendingOperation;
        check(browser.State.Filter == selected && browser.State.Rows.Length == 2 && browser.State.Activities.Length == 1 &&
            browser.State.MoneyFlow!.Fence == view.Fence && !browser.State.UsesDefaultPeriod, "Money browser navigation changed fence or source filter.");
        browser.Refresh(); await browser.PendingOperation;
        browser.OpenMoneyHistory(view, FlowCause.RouletteBonus); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.MoneyFlow != view,
            "Old money source button selected a replacement snapshot.");
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.Filter.Cause is null && browser.State.Filter.ItemId is null && browser.State.MoneyFlow is not null,
            "Reset left a hidden automatic source condition.");
        await browser.StopAsync();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { await reader.MoneyFlowAsync(range, cancellationToken: cancelled.Token); check(false, "Cancelled money read completed."); }
        catch (OperationCanceledException) { check(true, "Cancelled money read stopped."); }
        try { await reader.MoneyFlowAsync(range, dataset: Guid.NewGuid()); check(false, "Foreign money dataset accepted."); }
        catch (InvalidOperationException) { check(true, "Foreign money dataset rejected."); }
        try { await reader.HistoryAsync(filter with { Cause = (FlowCause)999 }); check(false, "Invalid money cause accepted."); }
        catch (ArgumentException) { check(true, "Invalid money cause rejected."); }
        await File.WriteAllTextAsync(Path.Combine(root, "money-flow", "summary.json"), JsonSerializer.Serialize(new
        { Synthetic = true, snapshot, AfterRecovery = changed, OriginalRecordCount = originals.Count,
            Runtime = Environment.Version.ToString(), Scope = "Offline SQLite and managed controller; not game observations or visual UI validation." }, new JsonSerializerOptions { WriteIndented = true }));
        await ScopeAsync(root, check);
    }

    private static async Task ScopeAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9951);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        var range = new HistoryRange(at, at.AddMinutes(30));
        var domain = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var path = Path.Combine(root, "money-scope", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var empty = await reader.MoneyFlowAsync(range);
        check(empty.LastBalance is null && empty.BalanceCoverage is null && empty.ObservedNet is null &&
            empty.UnexplainedNet(true) is null && empty.Sources.IsEmpty, "Never-observed money became known zero.");
        long seq = 0;
        void Enqueue(CaptureEnvelope envelope)
        { if (writer.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Money scope admission failed."); }
        Enqueue(new(character, new(session.Id, "money-scope", ++seq), at.AddTicks(-1), seq, "offline", "synthetic known zero",
            [new(domain, 1, true, true, [new(gil, "Gil", true, null, 0)])], []));
        await writer.FlushAsync();
        var zero = await reader.MoneyFlowAsync(range);
        check(zero.LastBalance == 0 && zero.BalanceCoverage == DomainCoverage.LastKnown && zero.ObservedNet is null && zero.BaselineValues == 0,
            "Known zero/baseline outside period was confused with missing observations.");
        void Flow(long amount, FlowKind kind, FlowCause cause, Confidence confidence = Confidence.Confirmed,
            bool verified = true, AssetKey? asset = null, LedgerDomain? location = null, bool currency = true, DateTimeOffset? time = null)
        {
            Enqueue(new(character, new(session.Id, "money-scope", ++seq), time ?? at, seq, "offline", "synthetic financial boundary",
                [], [new(location ?? domain, asset ?? gil, "sample", currency, kind, amount, confidence, verified, "synthetic",
                    IsOutflow: kind == FlowKind.Expenditure, Cause: cause)]));
        }
        Flow(120, FlowKind.Acquisition, FlowCause.NpcSale);
        Flow(30, FlowKind.Expenditure, FlowCause.NpcPurchase);
        Flow(10, FlowKind.Acquisition, FlowCause.RouletteBonus, Confidence.Estimated);
        Flow(70, FlowKind.Transfer, FlowCause.Unspecified);
        Flow(80, FlowKind.Conversion, FlowCause.ItemExchange);
        Flow(50, FlowKind.Unknown, FlowCause.Unspecified, Confidence.Unclassified);
        Flow(1000, FlowKind.Acquisition, FlowCause.NpcSale, verified: false);
        Flow(2000, FlowKind.Acquisition, FlowCause.NpcSale, asset: new(AssetNamespace.Item, 2));
        Flow(3000, FlowKind.Acquisition, FlowCause.NpcSale, currency: false);
        Flow(4000, FlowKind.Acquisition, FlowCause.NpcSale, location: new("retainer", 99, 2000));
        Flow(5000, FlowKind.Acquisition, FlowCause.NpcSale, time: range.ToUtc);
        Flow(6000, FlowKind.Acquisition, FlowCause.NpcSale, time: range.FromUtc.AddTicks(-1));
        await writer.FlushAsync();
        var result = await reader.MoneyFlowAsync(range);
        check(result.Income(false) == 120 && result.Income(true) == 130 && result.Expense(true) == 30 && result.ClassifiedNet(true) == 100,
            "Body money report mixed units, retainer, exclusive boundaries, conversions, transfers or rejected evidence.");
        check(result.Sources.Length == 3 && result.UnresolvedIn == 50 && result.UnresolvedOut == 0 && result.ObservedNet is null,
            "Financial flows invented raw quantity observations or lost independent unknown amount.");
        var sale = result.Sources.Single(row => row.Cause == FlowCause.NpcSale);
        check(result.IncomeShare(sale, false) == 1m && result.IncomeShare(sale, true) == 120m / 130,
            "Source share used hidden estimates or another unit in its denominator.");
        var purchase = result.History(FlowCause.NpcPurchase);
        var p = await reader.ActivitiesAsync(purchase);
        check(p.Items.Length == 1 && p.Items[0].Cause == FlowCause.NpcPurchase, "Expense source button returned income/other units.");
        var gapOnly = await reader.HistoryAsync(purchase with { GapsOnly = true });
        check(gapOnly.Items.IsEmpty, "Automatic source condition bypassed gap-only filter.");
        // Legacy optional indexes are absent in read-only old databases. Filtering stays correct.
        using (var db = SqliteRuntime.Open(path, false))
        {
            SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_parent");
            SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_log");
        }
        var old = await reader.ActivitiesAsync(purchase);
        check(old.Items.Select(row => row.RootCommit).SequenceEqual(p.Items.Select(row => row.RootCommit)),
            "Money cause filter required optional indexes or changed old database results.");
        var unchanged = await reader.MoneyFlowAsync(range);
        check(unchanged.Income(true) == result.Income(true) && unchanged.LastBalance == 0, "Legacy read mutated the money report.");
        try { await reader.MoneyFlowAsync(range, revision: Guid.NewGuid()); check(false, "Foreign revision accepted."); }
        catch (InvalidOperationException) { check(true, "Foreign money revision rejected."); }
    }
}
