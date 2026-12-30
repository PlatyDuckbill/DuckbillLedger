using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class FlowTrendScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9871);
    private static readonly LedgerDomain Domain = new("character", Character.ContentId, 0);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 42), Hq = new(AssetNamespace.Item, 42, true), Event = new(AssetNamespace.EventItem, 42);
    private static readonly DateTimeOffset At = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(3)));
    private sealed class ZoneClock(TimeZoneInfo zone) : TimeProvider
    { public TimeZoneInfo Zone = zone; public override TimeZoneInfo LocalTimeZone => Zone; }
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or OperationCanceledException) { check(true, message); return; } check(false, message); }
    private static async Task<List<PeriodFlowRow>> Collect(LedgerReader reader, StatisticsPage first, HistoryFilter? filter = null)
    {
        var result = new List<PeriodFlowRow>(); var page = first;
        for (var i = 0; ; i++)
        {
            if (i > 20) throw new InvalidOperationException("Unbounded flow trend parity fixture.");
            result.AddRange(page.Rows); if (page.Next is null) return result;
            page = await reader.StatisticsAsync(filter ?? Filter, page.Period, TimeZoneInfo.FromSerializedString(page.CalendarRules),
                cursor: page.Next, windowToUtc: page.WindowToUtc, fence: first.Fence, dataset: first.Dataset, revision: first.Revision);
        }
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "flow-trends"); var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character); long sequence = 0;
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        void Enqueue(CaptureEnvelope value) { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Flow trend fixture admission failed."); }
        CaptureEnvelope Capture(DateTimeOffset at, params FlowLeg[] legs) => new(Character, new(session.Id, "flow-trend-test", ++sequence), at,
            sequence, "offline-check/v1", "synthetic financial trend", [], [.. legs]);
        FlowLeg Leg(FlowKind kind, long quantity, Confidence confidence = Confidence.Confirmed, bool outflow = false,
            AssetKey? asset = null, bool currency = false, FlowCause cause = FlowCause.Unspecified) =>
            new(Domain, asset ?? Item, "original trend", currency, kind, quantity, confidence, true, "synthetic flow", outflow, Cause: cause);
        Enqueue(Capture(At.AddDays(-2)) with { Updates = [new(Domain, 1, true, true, [new(Item, "baseline", false, null, 100)])] });
        Enqueue(Capture(At, Leg(FlowKind.Acquisition, 10)));
        Enqueue(Capture(At.AddDays(1), Leg(FlowKind.Expenditure, 3)));
        Enqueue(Capture(At.AddDays(1), Leg(FlowKind.Acquisition, 7, Confidence.Estimated)));
        Enqueue(Capture(At.AddDays(1), Leg(FlowKind.Conversion, 4), Leg(FlowKind.Conversion, 6, outflow: true)));
        Enqueue(Capture(At.AddDays(1), Leg(FlowKind.Unknown, 5, Confidence.Unclassified)));
        Enqueue(Capture(At.AddDays(1), Leg(FlowKind.Transfer, 100)));
        Enqueue(Capture(At.AddDays(1), Leg(FlowKind.Acquisition, 50)) with { Updates = [new(Domain, 1, false, true, [new(Item, "rejected", false, 999, 1)])] });
        Enqueue(Capture(At.AddDays(2), Leg(FlowKind.Acquisition, 999, currency: true), Leg(FlowKind.Acquisition, 33, asset: Hq),
            Leg(FlowKind.Acquisition, 44, asset: Event), Leg(FlowKind.Acquisition, 55, Confidence.Estimated, cause: FlowCause.ItemObtained)));
        Enqueue(Capture(Filter.Range.ToUtc, Leg(FlowKind.Acquisition, 5000)));
        for (uint id = 100; id < 405; id++) Enqueue(Capture(At, Leg(FlowKind.Acquisition, 1, asset: new(AssetNamespace.Item, id))));
        await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var broad = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var all = await Collect(reader, broad); var trend = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc,
            fence: broad.Fence, dataset: broad.Dataset, revision: broad.Revision);
        check(broad.Rows.Length == 200 && broad.Next is not null && trend.Points.Length == 4 && trend.Source.Rows.Length == 2 && trend.Source.Next is null,
            "Financial trend used only visible rows or failed to bound its complete exact-selection calendar series.");
        check(trend.Points.Where(p => p.HasRecords).Select(p => p.Values).SequenceEqual(all.Where(r => r.Asset == Item && !r.IsCurrency && r.Cause == FlowCause.Unspecified).OrderBy(r => r.FromUtc)),
            "Exact trend disagreed with all ordinary statistics pages.");
        var day = trend.Points.Single(p => p.Values.FromUtc == At.AddDays(1));
        check(day.Values.Confirmed == new PeriodAmounts(0, 3, 4, 6) && day.Values.Estimated == new PeriodAmounts(7, 0, 0, 0) &&
            day.Values.UnresolvedLegs == 2 && day.Values.TransferLegs == 1 && trend.Points.Sum(p => p.Values.Confirmed.Acquired) == 10,
            "Trend mixed baseline, estimated, unknown, failed evidence, transfers, conversion or exclusive end into confirmed financial amounts.");
        check(trend.Points.Count(p => !p.HasRecords) == 2 && trend.Points.Where(p => !p.HasRecords).All(p => p.Values.Confirmed == new PeriodAmounts(0, 0, 0, 0)),
            "Empty calendar periods were omitted or treated as matching balance observations.");
        var hq = await reader.FlowTrendAsync(Filter, Hq, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var ev = await reader.FlowTrendAsync(Filter, Event, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var currency = await reader.FlowTrendAsync(Filter, Item, true, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var obtained = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.ItemObtained, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(hq.Points.Sum(p => p.Values.Confirmed.Acquired) == 33 && ev.Points.Sum(p => p.Values.Confirmed.Acquired) == 44 &&
            currency.Points.Sum(p => p.Values.Confirmed.Acquired) == 999 && obtained.Points.Sum(p => p.Values.Estimated.Acquired) == 55,
            "Trend merged exact HQ/namespace/currency/cause selections with equal numeric IDs.");
        var estimated = await reader.FlowTrendAsync(Filter with { Confidence = Confidence.Estimated, Domain = Domain.ToString(), ItemId = Item.Id }, Item, false,
            FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var gaps = await reader.FlowTrendAsync(Filter with { GapsOnly = true }, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(estimated.Points.Sum(p => p.Values.Estimated.Acquired) == 7 && estimated.Points.Sum(p => p.Values.Confirmed.Expended) == 0 &&
            gaps.Points.Sum(p => p.Values.UnresolvedLegs) == 1 && gaps.Points.Sum(p => p.Values.Confirmed.Acquired) == 0,
            "Trend ignored ordinary confidence/item/domain/gap semantics or promoted a rejected flow.");
        foreach (var period in new[] { StatisticsPeriod.Week, StatisticsPeriod.Month })
            check((await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, period, TimeZoneInfo.Utc)).Points.Sum(p => p.Values.Confirmed.Acquired) == 10,
                "Weekly/monthly trend changed the selected financial amount.");
        Enqueue(Capture(At, Leg(FlowKind.Acquisition, 123))); await writer.FlushAsync();
        var frozen = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc,
            fence: broad.Fence, dataset: broad.Dataset, revision: broad.Revision);
        check(frozen.Points.SequenceEqual(trend.Points) && (await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points.Sum(p => p.Values.Confirmed.Acquired) == 133,
            "Trend included a late record before refresh or fresh query failed to see it.");
        check(await LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, broad, Path.Combine(folder, "ordinary-statistics.csv")) == all.Count,
            "Private exact trend filters leaked into ordinary complete statistics CSV.");
        var longFilter = Filter with { Range = new(At.AddDays(-270), Filter.Range.ToUtc) };
        var recent = await reader.FlowTrendAsync(longFilter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var older = await reader.FlowTrendAsync(longFilter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc,
            recent.Source.OlderWindowToUtc, recent.Source.Fence, recent.Source.Dataset, recent.Source.Revision);
        check(recent.Points.Length == 128 && older.Points.Length == 128 && older.Points.All(p => !p.HasRecords) &&
            older.Source.WindowToUtc == recent.Source.WindowFromUtc, "Trend materialized an unbounded calendar, lost older windows or fabricated old records.");
        await Throws(() => reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc, dataset: Guid.NewGuid()), check, "Trend accepted foreign dataset.");
        await Throws(() => reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc, revision: Guid.NewGuid()), check, "Trend accepted stale revision.");
        using (var token = new CancellationTokenSource())
        {
            token.Cancel();
            await Throws(() => reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc, cancellationToken: token.Token), check, "Trend ignored query cancellation.");
        }
        var clock = new ZoneClock(TimeZoneInfo.Utc); var browser = new LedgerBrowser(timeProvider: clock);
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(Filter with { ItemId = Item.Id }, false); await browser.PendingOperation;
            browser.LoadStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
            var source = browser.State.Statistics!; var selected = source.Rows.First(r => r.Asset == Item && !r.IsCurrency && r.Cause == FlowCause.Unspecified);
            clock.Zone = TimeZoneInfo.CreateCustomTimeZone("Offline-Trend-KST", TimeSpan.FromHours(9), "Offline KST", "Offline KST");
            browser.LoadFlowTrend(selected, source); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.FlowTrend is { } prepared && prepared.Source.Fence == source.Fence &&
                prepared.Source.TimeZone == TimeZoneInfo.Utc.Id && prepared.Points.All(p => p.Values.FromLocal.Offset == TimeSpan.Zero),
                "Trend browser lost the displayed source fence/calendar when current local rules changed.");
            browser.LoadFlowTrend(selected with { Asset = new(AssetNamespace.Item, 99999) }, source); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.FlowTrend is null, "Failed trend selection retained the previous asset's chart.");
            browser.LoadFlowTrend(selected, source); await browser.PendingOperation;
            browser.NextStatistics(first: true); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.FlowTrend is null, "Statistics page change retained the previous trend selection.");
            browser.LoadFlowTrend(selected, source); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.FlowTrend is null, "An old statistics row could load a trend after its page was replaced.");
            browser.LoadStatistics(StatisticsPeriod.Day, refresh: true); await browser.PendingOperation;
            var current = browser.State.Statistics!; browser.LoadFlowTrend(current.Rows[0], current); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.FlowTrend?.Source.TimeZone == clock.Zone.Id, "Explicit statistics refresh failed to adopt the new chart calendar.");
            browser.Refresh(Filter, false); await browser.PendingOperation;
            check(browser.State.FlowTrend is null, "Source/filter refresh retained a stale trend.");
        }
        finally { await browser.StopAsync(); }
        await writer.DisposeAsync();
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        var restored = await LedgerDataManagement.RestoreClosedAsync(reader, preview);
        await Throws(() => reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc,
            fence: broad.Fence, dataset: broad.Dataset, revision: broad.Revision), check, "Trend accepted a frozen source after actual closed restore.");
        check(File.Exists(restored.PreservedOriginal), "Trend restore regression did not preserve the original source.");
        await DerivedAsync(folder, check);
        Console.WriteLine("Exact financial trends, all-page parity, zero-record periods, quality separation, calendar/fence and actual browser/restore passed.");
    }

    private static async Task DerivedAsync(string folder, Action<bool, string> check)
    {
        var path = Path.Combine(folder, "derived.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var baseline = new CaptureEnvelope(Character, new(session.Id, CharacterInventoryProjector.Source, 1), At, 0, "offline-check/v1", "synthetic baseline",
            [new(Domain, 1, true, true, [new(Item, "item", false, null, 100)])], []);
        var quantity = new CaptureEnvelope(Character, new(session.Id, CharacterInventoryProjector.Source, 2), At.AddSeconds(1), 1000, "offline-check/v1", "synthetic quantity",
            [new(Domain, 1, false, true, [new(Item, "item", false, 100, 99)])],
            [new(Domain, Item, "item", false, FlowKind.Unknown, 1, Confidence.Unclassified, true, "synthetic raw", IsOutflow: true)]);
        var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 535, CauseActor.Local, Item, 1, 0, At.AddSeconds(1.1), 1100);
        var original = new CaptureEnvelope(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
        var matcher = new CharacterCauseMatcher(1000); matcher.Begin(session); matcher.AddQuantity(quantity); matcher.AddLog(log);
        var derived = matcher.Advance(3000).Single();
        foreach (var e in new[] { baseline, quantity, original }) if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Derived trend fixture rejected.");
        await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var raw = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        if (writer.TryEnqueue(derived) != AdmissionResult.Accepted) throw new InvalidOperationException("Derived trend fixture rejected."); await writer.FlushAsync();
        var before = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc,
            fence: raw.Source.Fence, dataset: raw.Source.Dataset, revision: raw.Source.Revision);
        var replaced = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.Unspecified, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var use = await reader.FlowTrendAsync(Filter, Item, false, FlowCause.ItemUse, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(raw.Points.Sum(p => p.Values.UnresolvedLegs) == 1 && before.Points.SequenceEqual(raw.Points) &&
            replaced.Points.All(p => !p.HasRecords) && use.Points.Sum(p => p.Values.Confirmed.Expended) == 1,
            "Trend double-counted a supplemented raw unknown, suppressed it before the fence or failed quantity/log proof.");
    }
}
