using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class StatisticsScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9821);
    private static readonly LedgerDomain Domain = new("character", Character.ContentId, 2000);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Offline-KST", TimeSpan.FromHours(9), "Offline KST", "Offline KST");
    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
    private static readonly HistoryFilter Filter = new(new(At("2026-10-31T14:59:00Z"), At("2026-11-03T15:00:00Z")));
    private static async Task<List<PeriodFlowRow>> AllAsync(LedgerReader reader, HistoryFilter filter, StatisticsPeriod period, long? fence = null)
    {
        var result = new List<PeriodFlowRow>(); var page = await reader.StatisticsAsync(filter, period, Zone, fence: fence);
        for (var iteration = 0; ; iteration++)
        {
            if (iteration > 100) throw new InvalidOperationException("Unbounded statistics paging fixture.");
            result.AddRange(page.Rows);
            if (page.Next is null && page.OlderWindowToUtc is null) break;
            page = await reader.StatisticsAsync(filter, period, Zone, cursor: page.Next,
                windowToUtc: page.Next is not null ? page.WindowToUtc : page.OlderWindowToUtc,
                fence: page.Fence, dataset: page.Dataset, revision: page.Revision);
        }
        return result;
    }
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or OperationCanceledException) { check(true, message); return; } check(false, message); }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "statistics", "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character); long sequence = 0;
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        void Flow(DateTimeOffset at, FlowKind kind, long quantity, Confidence confidence = Confidence.Confirmed,
            bool verified = true, AssetKey? asset = null, bool outflow = false, FlowCause cause = FlowCause.Unspecified)
        {
            var value = asset ?? Gil;
            writer.TryEnqueue(new(Character, new(session.Id, "statistics-test", ++sequence), at, sequence, "offline-check/v1", "synthetic statistics",
                [], [new(Domain, value, "sample " + value.Id, value == Gil, kind, quantity, confidence, verified, "synthetic flow", IsOutflow: outflow, Cause: cause)]));
        }
        try
        {
            writer.TryEnqueue(new(Character, new(session.Id, "statistics-test", ++sequence), Filter.Range.FromUtc.AddMinutes(-1), sequence, "offline-check/v1", "synthetic baseline",
                [new(Domain, 1, true, true, [new(Gil, "Gil", true, null, 999)])], []));
            Flow(Filter.Range.FromUtc, FlowKind.Acquisition, 10);
            Flow(At("2026-10-31T15:00:00Z"), FlowKind.Expenditure, 3);
            Flow(At("2026-11-01T15:00:00Z"), FlowKind.Acquisition, 7, Confidence.Estimated);
            Flow(At("2026-11-02T00:00:00Z"), FlowKind.Unknown, 5, Confidence.Unclassified);
            Flow(At("2026-11-02T01:00:00Z"), FlowKind.Transfer, 100);
            Flow(At("2026-11-02T02:00:00Z"), FlowKind.Conversion, 4);
            Flow(At("2026-11-02T02:00:00Z"), FlowKind.Conversion, 6, outflow: true);
            Flow(At("2026-11-02T03:00:00Z"), FlowKind.Acquisition, 50, verified: false);
            Flow(At("2026-11-03T00:00:00Z"), FlowKind.Acquisition, 11, asset: new(AssetNamespace.Item, 2), cause: FlowCause.ItemObtained);
            Flow(Filter.Range.ToUtc, FlowKind.Acquisition, 500);
            for (uint id = 100; id < 405; id++) Flow(At("2026-11-03T00:00:00Z"), FlowKind.Acquisition, 1, asset: new(AssetNamespace.Item, id));
            Flow(At("2026-11-03T00:00:00Z"), FlowKind.Acquisition, 2, asset: new(AssetNamespace.Item, 100), cause: FlowCause.ItemObtained);
            Flow(At("2025-01-01T12:00:00Z"), FlowKind.Acquisition, 123);
            await writer.FlushAsync();
            var snapshot = await reader.DashboardAsync(Filter);
            foreach (var period in Enum.GetValues<StatisticsPeriod>())
            {
                var rows = await AllAsync(reader, Filter, period);
                var gil = rows.Where(r => r.Asset == Gil).ToArray();
                check(gil.Sum(r => r.Confirmed.Acquired) == 10 && gil.Sum(r => r.Confirmed.Expended) == 3 &&
                    gil.Sum(r => r.Confirmed.ConversionIn) == 4 && gil.Sum(r => r.Confirmed.ConversionOut) == 6 &&
                    gil.Sum(r => r.Estimated.Acquired) == 7 && gil.Sum(r => r.UnresolvedLegs) == 2 && gil.Sum(r => r.TransferLegs) == 1,
                    period + ": statistics mixed unknown, estimated, transfers, conversion, baseline or exclusive boundary into confirmed income.");
                check(rows.Select(r => r.Asset).ToHashSet().SetEquals(snapshot.Totals.Select(t => t.Asset)) && rows.GroupBy(r => r.Asset).All(group =>
                {
                    var total = snapshot.Totals.Single(t => t.Asset == group.Key);
                    return group.Sum(r => r.Confirmed.Acquired) == total.Acquired && group.Sum(r => r.Confirmed.Expended) == total.Expended &&
                        group.Sum(r => r.Confirmed.ConversionIn) == total.ConversionIn && group.Sum(r => r.Confirmed.ConversionOut) == total.ConversionOut;
                }), period + ": page/window aggregation disagreed with actual dashboard totals.");
                check(rows.Select(r => (r.FromUtc, r.Asset, r.Cause)).Distinct().Count() == rows.Count && rows.All(r => r.FromUtc >= Filter.Range.FromUtc && r.ToUtc <= Filter.Range.ToUtc),
                    period + ": stable statistics cursor duplicated/missed group keys or escaped the period.");
            }
            var daily = await AllAsync(reader, Filter with { ItemId = 1 }, StatisticsPeriod.Day);
            check(daily.Any(r => r.FromUtc == Filter.Range.FromUtc && r.ToUtc == At("2026-10-31T15:00:00Z") && r.Confirmed.Acquired == 10) &&
                daily.Any(r => r.FromUtc == At("2026-10-31T15:00:00Z") && r.Confirmed.Expended == 3),
                "Local midnight and clipped first day used UTC calendar dates.");
            var weekly = await AllAsync(reader, Filter with { ItemId = 1 }, StatisticsPeriod.Week);
            check(weekly.Count == 2 && weekly.Single(r => r.Estimated.Acquired == 7).FromUtc == At("2026-11-01T15:00:00Z"),
                "Weekly statistics did not start on local Monday.");
            var monthly = await AllAsync(reader, Filter with { ItemId = 1 }, StatisticsPeriod.Month);
            check(monthly.Count == 2 && monthly.Any(r => r.FromUtc == At("2026-10-31T15:00:00Z")), "Month boundary used UTC instead of local calendar.");
            var estimated = await AllAsync(reader, Filter with { ItemId = 1, Domain = Domain.ToString(), Confidence = Confidence.Estimated }, StatisticsPeriod.Day);
            check(estimated.Count == 1 && estimated[0].Estimated.Acquired == 7 && estimated[0].Confirmed.Acquired == 0,
                "Statistics lost item/location/confidence filter semantics.");
            check((await AllAsync(reader, Filter with { GapsOnly = true }, StatisticsPeriod.Day)).Count == 0 &&
                (await AllAsync(reader, Filter with { ItemId = 9999 }, StatisticsPeriod.Day)).Count == 0,
                "Empty/gap statistics invented rows or an observed zero balance.");
            var first = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, Zone);
            check(first.Rows.Length == 200 && first.Next is not null, "Statistics did not enforce a bounded 200-row page.");
            Flow(At("2026-11-03T00:00:00Z"), FlowKind.Acquisition, 999, asset: new(AssetNamespace.Item, 499)); await writer.FlushAsync();
            var frozen = await AllAsync(reader, Filter, StatisticsPeriod.Day, first.Fence);
            check(!frozen.Any(r => r.Asset.Id == 499), "Frozen statistics included a later commit with an earlier observation time.");
            var longFilter = Filter with { Range = new(At("2025-01-01T00:00:00Z"), Filter.Range.ToUtc) };
            var window = await reader.StatisticsAsync(longFilter, StatisticsPeriod.Day, Zone);
            check(window.OlderWindowToUtc is not null && window.WindowToUtc - window.WindowFromUtc <= TimeSpan.FromDays(128),
                "Long statistics materialized an unbounded number of calendar buckets.");
            check((await AllAsync(reader, longFilter with { ItemId = 1 }, StatisticsPeriod.Day)).Sum(r => r.Confirmed.Acquired) == 133,
                "Older statistics windows skipped or counted a boundary twice.");
            await Throws(() => reader.StatisticsAsync(Filter, StatisticsPeriod.Day, Zone, dataset: Guid.NewGuid()), check, "Foreign statistics dataset accepted.");
            await Throws(() => reader.StatisticsAsync(Filter, StatisticsPeriod.Day, Zone, revision: Guid.NewGuid()), check, "Pre-restore statistics revision accepted.");
            using (var token = new CancellationTokenSource()) { token.Cancel(); await Throws(() => reader.StatisticsAsync(Filter, StatisticsPeriod.Day, Zone, cancellationToken: token.Token), check, "Statistics ignored cancellation."); }
            var browser = new LedgerBrowser();
            try
            {
                browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
                browser.Refresh(Filter, false); await browser.PendingOperation;
                browser.LoadStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Statistics?.Rows.Length == 200, "Actual statistics browser route was not connected to saved rows.");
                var browserFence = browser.State.Statistics!.Fence;
                browser.NextStatistics(); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Statistics!.Rows.Length > 0 && browser.State.Statistics.Fence == browserFence,
                    "Statistics next page lost the same snapshot or failed to query.");
                browser.NextStatistics(first: true); await browser.PendingOperation;
                check(browser.State.Statistics!.Rows.Length == 200 && browser.State.Statistics.Fence == browserFence, "Statistics first-page navigation changed its saved boundary.");
                Flow(At("2026-11-03T00:00:00Z"), FlowKind.Acquisition, 777, asset: new(AssetNamespace.Item, 501)); await writer.FlushAsync();
                browser.LoadStatistics(StatisticsPeriod.Day, refresh: true); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Statistics!.Fence > browserFence,
                    "Explicit statistics refresh kept the old dashboard commit boundary.");
                browser.Refresh(Filter with { ItemId = 1 }, false); await browser.PendingOperation;
                check(browser.State.Statistics is null, "Filter/source refresh left stale prepared statistics visible.");
            }
            finally { await browser.StopAsync(); }
            CalendarTransitions(check);
        }
        finally { await writer.DisposeAsync(); }
        Console.WriteLine("Saved daily/weekly/monthly statistics, calendar/DST, frozen pages/windows, filters and financial parity passed.");
    }

    private static void CalendarTransitions(Action<bool, string> check)
    {
        var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
        var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2030, 12, 31), TimeSpan.FromHours(1), start, end);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Offline-DST", TimeSpan.FromHours(-5), "Offline DST", "Standard", "Daylight", [rule]);
        var fall = LedgerReader.StatisticsBuckets(At("2026-11-01T04:00:00Z"), At("2026-11-02T05:00:00Z"), StatisticsPeriod.Day, zone);
        var spring = LedgerReader.StatisticsBuckets(At("2026-03-08T05:00:00Z"), At("2026-03-09T04:00:00Z"), StatisticsPeriod.Day, zone);
        check(fall.Length == 1 && fall[0][1] - fall[0][0] == TimeSpan.FromHours(25).Ticks && spring.Length == 1 && spring[0][1] - spring[0][0] == TimeSpan.FromHours(23).Ticks,
            "Local calendar statistics assumed every day is exactly 24 hours.");
    }
}
