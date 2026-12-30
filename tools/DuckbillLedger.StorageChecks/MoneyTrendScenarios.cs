using System.Text.Json;
using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyTrendScenarios
{
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string label)
    {
        try { await action(); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or OperationCanceledException)
        { check(true, label); return; }
        check(false, label);
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9952);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var at = DateTimeOffset.Parse("2026-10-31T10:00:00Z");
        var range = new HistoryRange(at, at.AddDays(4));
        var path = Path.Combine(root, "money-trend", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        long seq = 0;
        void Enqueue(CaptureEnvelope value)
        { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Money trend fixture admission failed."); }
        CaptureEnvelope Quantity(DateTimeOffset time, long? before, long after) => new(character,
            new(session.Id, CharacterInventoryProjector.Source, ++seq), time, seq * 1000,
            "offline-money-trend/v1", "synthetic money trend quantity",
            [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, after)])], before is { } b && b != after
                ? [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - b), Confidence.Unclassified, true,
                    "synthetic unknown", IsOutflow: after < b)] : []);
        void Flow(DateTimeOffset time, long quantity, FlowKind kind, Confidence confidence = Confidence.Confirmed,
            bool verified = true, bool currency = true, AssetKey? asset = null, LedgerDomain? domain = null)
        {
            Enqueue(new(character, new(session.Id, "money-trend", ++seq), time, seq, "offline", "synthetic money trend flow", [],
                [new(domain ?? wallet, asset ?? gil, "sample", currency, kind, quantity, confidence, verified, "synthetic",
                    IsOutflow: kind == FlowKind.Expenditure, Cause: kind == FlowKind.Expenditure ? FlowCause.NpcPurchase : FlowCause.NpcSale)]));
        }
        Enqueue(Quantity(at.AddTicks(-1), null, 1000));
        var q = Quantity(at, 1000, 1100);
        var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++seq), Guid.NewGuid(), 2246,
            CauseActor.Local, gil, 100, 0, at, q.MonotonicTicks);
        var matcher = new CharacterCauseMatcher(1000); matcher.Begin(session); matcher.AddQuantity(q); matcher.AddLog(log);
        var receipt = matcher.Advance(q.MonotonicTicks + 2000).Single() with { Id = new(session.Id, CauseLogContracts.FlowSource, ++seq) };
        Enqueue(q); Enqueue(new(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []));
        await writer.FlushAsync();
        var before = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(before.Points.Sum(point => point.UnresolvedIn) == 100 && before.Points.Sum(point => point.Amounts.Income(true)) == 0,
            "Money chart invented classification before accepted receipt.");
        Enqueue(receipt);
        Flow(at.AddHours(1), 200, FlowKind.Acquisition);
        var dst = DateTimeOffset.Parse("2026-11-01T06:00:00Z");
        Flow(dst, 30, FlowKind.Expenditure); Flow(dst.AddMinutes(1), 40, FlowKind.Acquisition, Confidence.Estimated);
        Flow(dst, 25, FlowKind.Conversion); Flow(dst, 70, FlowKind.Transfer);
        Flow(dst, 700, FlowKind.Acquisition, verified: false);
        Flow(dst, 800, FlowKind.Acquisition, currency: false);
        Flow(dst, 900, FlowKind.Acquisition, asset: new(AssetNamespace.Item, 2));
        Flow(dst, 1000, FlowKind.Acquisition, domain: new("retainer", 99, 2000));
        Flow(range.ToUtc, 9000, FlowKind.Acquisition);
        Enqueue(Quantity(at.AddDays(2), 1100, 1050));
        Enqueue(Quantity(at.AddDays(2).AddHours(1), 999, 100));
        Enqueue(Quantity(at.AddDays(2).AddHours(2), null, 2050));
        await writer.FlushAsync();
        var summary = await reader.MoneyFlowAsync(range);
        var kst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        foreach (var zone in new[] { TimeZoneInfo.Utc, kst, ny })
        foreach (var period in Enum.GetValues<StatisticsPeriod>())
        {
            var chart = await reader.MoneyTrendAsync(range, period, zone, fence: summary.Fence, dataset: summary.Dataset, revision: summary.Revision);
            check(chart.Matches(summary) && chart.Points.Sum(p => p.Amounts.Income(true)) == summary.Income(true) &&
                chart.Points.Sum(p => p.Amounts.Expense(true)) == summary.Expense(true) && summary.Income(true) == 340 && summary.Expense(true) == 30,
                $"{zone.Id}/{period}: money chart/report parity or exact wallet/unit/flow/boundary isolation failed.");
            check(chart.Points.Sum(p => p.Amounts.Income(false)) == 200 && chart.Points.Sum(p => p.Amounts.Expense(false)) == 30 &&
                chart.Points.Sum(p => p.UnresolvedIn) == 0 && chart.Points.Sum(p => p.UnresolvedOut) == 50,
                $"{zone.Id}/{period}: chart mixed estimates, rejected evidence or replaced unknowns.");
            check(chart.Points.Sum(p => p.ObservedNet) == summary.ObservedNet && chart.Points.Sum(p => p.BaselineValues) == summary.BaselineValues &&
                chart.Points.Sum(p => p.UnappliedValues) == summary.UnappliedValues && chart.Points.Sum(p => p.GapRecords) == summary.GapRecords,
                $"{zone.Id}/{period}: quantity/baseline/unapplied/gap chart metadata disagreed with report.");
            check(chart.Points[0].FromUtc == range.FromUtc && chart.Points[^1].ToUtc == range.ToUtc &&
                chart.Points.Zip(chart.Points.Skip(1)).All(pair => pair.First.ToUtc == pair.Second.FromUtc) &&
                chart.Points.All(p => p.FromLocal.UtcDateTime == p.FromUtc.UtcDateTime && p.ToLocal.UtcDateTime == p.ToUtc.UtcDateTime),
                $"{zone.Id}/{period}: calendar partition clipped, overlapped, omitted or relabeled a period.");
            // Check the exact leg and stored interval across clipped local days, including
            // a DST transition. A source projection cannot supply an unresolved route.
            var unknown=chart.Points.Single(p=>p.HasUnresolvedGil());
            var route=chart.UnresolvedHistory(unknown)!;
            check(route==summary.UnresolvedHistory() with{Range=new(unknown.FromUtc,unknown.ToUtc)} && chart.OffersHistory(route) &&
                chart.Points.Where(p=>p!=unknown).All(p=>chart.UnresolvedHistory(p) is null),
                $"{zone.Id}/{period}: unresolved route included an empty interval or changed bounds.");
            foreach (var estimates in new[]{false,true})
            {
                var projection=chart.ForSource(FlowCause.NpcSale,estimates);
                check(!projection.OffersHistory(route)&&projection.UnresolvedHistory(unknown) is null&&
                    projection.Points.All(p=>!p.HasUnresolvedGil()&&projection.UnresolvedHistory(p) is null),
                    $"{zone.Id}/{period}: unresolved evidence leaked into a source.");
            }
            var exposed=await reader.UnresolvedGilAsync(route,chart.Fence,chart.Dataset,chart.Revision);
            check(exposed.Total==new UnresolvedGil(0,50) && exposed.Records==1 && exposed.LargestIncreases.IsEmpty &&
                exposed.LargestDecreases.Single().ObservedAt==at.AddDays(2),
                $"{zone.Id}/{period}: unresolved interval and original amount disagree.");
        }
        var daily = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny);
        check(daily.Points.Any(point => point.ToUtc - point.FromUtc == TimeSpan.FromHours(25)), "Money trend lost DST25hour calendar day.");
        check(daily.Points.Any(point => !point.HasEvidence && point.ObservedNet is null && point.Amounts.Income(true) == 0),
            "Empty interval was omitted or turned into an observed zero balance.");
        check(daily.Points.Where(point => point.ComparedValues == 0).All(point => point.ObservedNet is null && point.Difference(true) is null),
            "Money chart invented net/residual without a quantity comparison.");
        var longRange = new HistoryRange(at.AddDays(-450), range.ToUtc);
        var page = await reader.MoneyTrendAsync(longRange, StatisticsPeriod.Day, kst);
        var seen = new HashSet<long>(); long income = 0, expense = 0; var windows = 0;
        while (true)
        {
            if (++windows > 20) throw new InvalidOperationException("Unbounded money trend fixture.");
            check(page.Points.Length <= LedgerReader.StatisticsWindowPeriods && page.Points.All(p => seen.Add(p.FromUtc.UtcTicks)),
                "Money trend window exceeded bound or duplicated intervals.");
            income += page.Points.Sum(p => p.Amounts.Income(true)); expense += page.Points.Sum(p => p.Amounts.Expense(true));
            if (page.OlderWindowToUtc is null) break;
            var boundary = page.WindowFromUtc;
            page = await reader.MoneyTrendAsync(longRange, StatisticsPeriod.Day, TimeZoneInfo.FromSerializedString(page.CalendarRules),
                page.OlderWindowToUtc, page.Fence, page.Dataset, page.Revision);
            check(page.WindowToUtc == boundary, "Older money trend windows overlap or leave gaps.");
        }
        check(windows > 1 && page.WindowFromUtc == longRange.FromUtc && income == 340 && expense == 30,
            "Full long-range money trend paging lost classified amounts.");
        var frozen = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, fence: before.Fence);
        check(frozen.Points.Sum(p => p.Amounts.Income(true)) == 0 && frozen.Points.Sum(p => p.UnresolvedIn) == 100,
            "Frozen money chart used later classification to hide original unknowns.");
        var earlyUnknown=before.Points.Single(p=>p.HasUnresolvedGil());
        var earlySelection=before.UnresolvedHistory(earlyUnknown)!;
        var recovered=await reader.UnresolvedGilAsync(earlySelection,before.Fence,before.Dataset,before.Revision);
        var updated=await reader.MoneyTrendAsync(range,StatisticsPeriod.Day,TimeZoneInfo.Utc);
        check(before.OffersHistory(earlySelection)&&recovered.Total==new UnresolvedGil(100,0)&&recovered.LargestIncreases.Length==1,
            "Earlier chart lost the unresolved movement after a delayed receipt.");
        check(!updated.OffersHistory(earlySelection)&&updated.UnresolvedHistory(updated.Points[0]) is null&&
            (await reader.UnresolvedGilAsync(earlySelection,updated.Fence,updated.Dataset,updated.Revision)).Records==0,
            "New chart offered a resolved interval or left its ranked contribution active.");
        var browser = new LedgerBrowser(); browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        browser.Refresh(new(range, 42, new LedgerDomain("character", character.ContentId, 0).ToString()), false); await browser.PendingOperation;
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var display = browser.State.MoneyTrend!;
        check(browser.State.Error is null && display.Matches(browser.State.MoneyFlow!) && display.Points.Sum(p => p.Amounts.Income(true)) == 340,
            "Dashboard money trend inherited unrelated item/location filters.");
        var selected = display.Points.First(p => p.Amounts.Expense(true) > 0);
        var originalFence = display.Fence;
        // A newly committed old-time flow/holding must not leak into the clicked chart snapshot.
        Flow(dst, 7777, FlowKind.Acquisition); Enqueue(Quantity(at.AddDays(3), 2050, 2100)); await writer.FlushAsync();
        browser.OpenMoneyTrendHistory(display, selected); await browser.PendingOperation;
        var state = browser.State;
        check(state.Error is null && state.Filter.Range == new HistoryRange(selected.FromUtc, selected.ToUtc) && state.Filter.ItemId == 1 &&
            state.Filter.Domain == wallet.ToString() && state.Filter.Cause is null && !state.UsesDefaultPeriod && state.Page!.Fence == originalFence,
            "Chart click lost exact interval/wallet/frozen fence or kept unrelated conditions.");
        check(state.MoneyFlow!.Income(true) == selected.Amounts.Income(true) && state.MoneyFlow.Expense(true) == selected.Amounts.Expense(true) &&
            state.MoneyFlow.LastBalance is null && state.Dashboard!.Holdings.IsEmpty && state.AssetTotals.IsEmpty && state.MoneyTrend is null,
            "Chart navigation leaked later balances or retained stale summary/holdings/chart.");
        check(state.Dashboard!.Totals.Where(t => t.IsCurrency && t.Asset == gil).Sum(t => t.Acquired) == selected.Amounts.Income(false) &&
            state.Dashboard.Totals.Where(t => t.IsCurrency && t.Asset == gil).Sum(t => t.Expended) == selected.Amounts.Expense(false),
            "Chart click retained another period's confirmed dashboard totals.");
        var unchanged = state.Filter;
        browser.OpenMoneyTrendHistory(display, selected); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.Filter == unchanged, "Old chart button navigated a replaced interval snapshot.");
        browser.Refresh(new(longRange), false); await browser.PendingOperation;
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var newest = browser.State.MoneyTrend!;
        browser.NextMoneyTrend(); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.MoneyTrend!.WindowToUtc == newest.WindowFromUtc && browser.State.MoneyTrend.Fence == newest.Fence,
            "Actual money chart older button refreshed fence or ignored older window.");
        browser.NextMoneyTrend(first: true); await browser.PendingOperation;
        check(browser.State.MoneyTrend!.WindowFromUtc == newest.WindowFromUtc, "Actual money chart latest button failed.");
        browser.LoadMoneyTrend(StatisticsPeriod.Week); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.MoneyTrend!.Period == StatisticsPeriod.Week, "Money chart period selector kept old period.");
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.MoneyTrend is null, "Refresh/filter reset kept stale money chart.");
        await browser.StopAsync();
        using (var db = SqliteRuntime.Open(path, false))
        { SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_parent"); SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_log"); }
        var old = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, fence: daily.Fence);
        check(old.Points.SequenceEqual(daily.Points), "Money chart depended on optional indexes or changed old database results.");
        await Throws(() => reader.MoneyTrendAsync(range, (StatisticsPeriod)999, ny), check, "Invalid money chart period accepted.");
        await Throws(() => reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, range.FromUtc), check, "Empty money chart window accepted.");
        await Throws(() => reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, fence: -1), check, "Negative chart fence accepted.");
        await Throws(() => reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, dataset: Guid.NewGuid()), check, "Foreign chart dataset accepted.");
        await Throws(() => reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, revision: Guid.NewGuid()), check, "Foreign chart revision accepted.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Throws(() => reader.MoneyTrendAsync(range, StatisticsPeriod.Day, ny, cancellationToken: cancelled.Token), check, "Cancelled chart read continued.");
        await File.WriteAllTextAsync(Path.Combine(root, "money-trend", "summary.json"), JsonSerializer.Serialize(new
        { Synthetic = true, Range = range, Daily = daily, LongRangeWindows = windows, BrowserFence = originalFence,
            Scope = "Offline SQLite/calendar/controller; no native/game or visual UI verification." }, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static async Task BenchmarkAsync(string root, int count, Action<bool, string> check)
    {
        if (count is < 1000 or > 100_000) throw new ArgumentOutOfRangeException(nameof(count));
        var character = new CharacterKey(GameRegion.Korea, 9953);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var path = Path.Combine(root, "money-trend-benchmark", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        long income = 0, expense = 0;
        for (var i = 1; i <= count; i++)
        {
            var outflow = i % 2 == 0; var quantity = i % 100 + 1;
            if (outflow) expense += quantity; else income += quantity;
            var envelope = new CaptureEnvelope(character, new(session.Id, "money-chart-benchmark", i), at.AddMinutes(i), i,
                "offline", "synthetic many-record money chart", [], [new(wallet, gil, "Gil", true,
                    outflow ? FlowKind.Expenditure : FlowKind.Acquisition, quantity, i % 3 == 0 ? Confidence.Estimated : Confidence.Confirmed,
                    true, "synthetic", IsOutflow: outflow, Cause: outflow ? FlowCause.NpcPurchase : FlowCause.NpcSale)]);
            if (writer.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Money benchmark admission failed.");
            if (i % 1000 == 0) await writer.FlushAsync();
        }
        await writer.FlushAsync();
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var range = new HistoryRange(at.AddDays(-180), at.AddMinutes(count + 1));
        var watch = Stopwatch.StartNew(); var summary = await reader.MoneyFlowAsync(range); var summaryMs = watch.Elapsed.TotalMilliseconds;
        watch.Restart(); var chart = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc,
            fence: summary.Fence, dataset: summary.Dataset, revision: summary.Revision); var chartMs = watch.Elapsed.TotalMilliseconds;
        check(chart.Points.Length == LedgerReader.StatisticsWindowPeriods && chart.OlderWindowToUtc is not null &&
            chart.Points.Sum(p => p.Amounts.Income(true)) == income && chart.Points.Sum(p => p.Amounts.Expense(true)) == expense &&
            summary.Income(true) == income && summary.Expense(true) == expense,
            "Many-record money chart/report truncated an ordinary 200-row page or lost wallet amounts.");
        watch.Restart();
        var sales = chart.ForSource(FlowCause.NpcSale,true);
        var purchases = chart.ForSource(FlowCause.NpcPurchase,true);
        var salesConfirmed = chart.ForSource(FlowCause.NpcSale,false);
        var purchasesConfirmed = chart.ForSource(FlowCause.NpcPurchase,false);
        var filteredMs = watch.Elapsed.TotalMilliseconds;
        check(sales.Points.Sum(p=>p.Amounts.Income(true))==income && purchases.Points.Sum(p=>p.Amounts.Expense(true))==expense &&
            sales.Points.Sum(p=>p.FlowLegs)+purchases.Points.Sum(p=>p.FlowLegs)==count, "Dense source split lost records.");
        check(salesConfirmed.Points.Sum(p=>p.Amounts.Income(true))==summary.Income(false) &&
            purchasesConfirmed.Points.Sum(p=>p.Amounts.Expense(true))==summary.Expense(false) &&
            salesConfirmed.Points.Sum(p=>p.FlowLegs)+purchasesConfirmed.Points.Sum(p=>p.FlowLegs)==count-count/3,
            "Confirmed source split included estimates.");
        var export = Path.Combine(root,"money-trend-benchmark","all-intervals.csv");
        watch.Restart();
        var csvCount = await LedgerDataManagement.ExportMoneyCsvAsync(reader,
            new(new(MoneyCsvKind.Trend,true,StatisticsPeriod.Day),summary,TimeZoneInfo.Utc,chart,null),export);
        var csvMs = watch.Elapsed.TotalMilliseconds;
        var csv = MoneyHistoryScenarios.Csv(export);
        int Column(string label)=>Array.IndexOf(csv[0],label);
        var dates = csv.Skip(1).Where(row=>row[Column("scope")]=="Wallet").ToArray();
        var breakdown = csv.Skip(1).Where(row=>row[Column("scope")]=="Source").ToArray();
        long Amount(string[] row,string field)=>row[Column(field)]==""?0:long.Parse(row[Column(field)]);
        check(dates.Length==(range.ToUtc.AddTicks(-1).UtcDateTime.Date-range.FromUtc.UtcDateTime.Date).Days+1&&
            dates.Length+breakdown.Length==csvCount&&breakdown.Length==chart.Sources.Length&&
            dates.Sum(row=>Amount(row,"classified_legs"))==count&&breakdown.Sum(row=>Amount(row,"classified_legs"))==count,
            "Dense CSV lost calendar buckets or legs.");
        check(dates.Sum(row=>Amount(row,"income"))==income&&dates.Sum(row=>Amount(row,"expense"))==expense&&
            breakdown.Sum(row=>Amount(row,"income"))==income&&breakdown.Sum(row=>Amount(row,"expense"))==expense,
            "Dense CSV disagreed with wallet totals.");
        await File.WriteAllTextAsync(Path.Combine(root, "money-trend-benchmark", "timing.json"), JsonSerializer.Serialize(new
        { Synthetic = true, Records = count, Points = chart.Points.Length, SummaryMs = summaryMs, ChartMs = chartMs,
            Income = income, Expense = expense, DatabaseBytes = new FileInfo(path).Length,
            SourceRows = chart.Sources.Length, FourInMemorySelectionsMs = filteredMs,
            CsvRows = csvCount, CsvIntervals = dates.Length, CsvMs = csvMs,
            Runtime = Environment.Version.ToString(), Scope = "One uncontrolled-cache offline SQL measurement; not game capture/frame performance." }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
