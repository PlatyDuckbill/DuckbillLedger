using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class QuantityStatisticsScenarios
{
    private sealed class Progress(Action<StatisticsExportProgress> action) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => action(value); }
    private sealed class ZoneClock(TimeZoneInfo zone) : TimeProvider
    { public TimeZoneInfo Zone = zone; public override TimeZoneInfo LocalTimeZone => Zone; }
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9851);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 42), Event = new(AssetNamespace.EventItem, 42), Zero = new(AssetNamespace.Item, 43), BaselineOnly = new(AssetNamespace.Item, 44), Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = new(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryFilter Filter = new(new(At, At.AddDays(1)));
    private static LedgerDomain Domain(int container) => new("character", Character.ContentId, container);
    private static DomainUpdate Update(int container, bool baseline, params BalanceValue[] values) => new(Domain(container), 1, baseline, true, [.. values]);
    private static BalanceValue Value(AssetKey asset, long? before, long after, string name = "before-label", bool currency = false) => new(asset, name, currency, before, after);
    private static CaptureEnvelope Capture(LedgerSession session, long sequence, params DomainUpdate[] updates) => new(Character, new(session.Id, "quantity-stat-test", sequence),
        At.AddSeconds(sequence), sequence, "offline-check/v1", "synthetic quantity", [.. updates], []);
    private static async Task<List<QuantityPeriodRow>> Collect(LedgerReader reader, QuantityStatisticsPage first, HistoryFilter? filter = null)
    {
        var rows = new List<QuantityPeriodRow>(); var page = first;
        for (var i = 0; ; i++)
        {
            if (i > 30) throw new InvalidOperationException("Unbounded quantity cursor fixture.");
            rows.AddRange(page.Rows); if (page.Next is null && page.OlderWindowToUtc is null) return rows;
            page = await reader.QuantityStatisticsAsync(filter ?? Filter, page.Period, TimeZoneInfo.FromSerializedString(page.CalendarRules), page.Next,
                page.Next is not null ? page.WindowToUtc : page.OlderWindowToUtc, page.Fence, page.Dataset, page.Revision, pageSize: 2);
        }
    }
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or OperationCanceledException) { check(true, message); return; } check(false, message); }
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(","); var rows = new List<string[]>(); while (!parser.EndOfData) rows.Add(parser.ReadFields()!); return rows;
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "quantity-statistics"); var path = Path.Combine(folder, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        writer.TryEnqueue(Capture(session, 1, Update(4000, true),
            Update(0, true, Value(Item, null, 10), Value(Event, null, 5, "event-label"), Value(Zero, null, 0, "zero"), Value(BaselineOnly, null, 0, "baseline-only")),
            Update(1, true, Value(Item, null, 0)), Update(2000, true, Value(Gil, null, 100, "Gil", true))));
        writer.TryEnqueue(Capture(session, 2, Update(4000, false), Update(0, false, Value(Item, 10, 8), Value(Event, 5, 6, "event-label"), Value(Zero, 0, 0, "zero")),
            Update(2000, false, Value(Gil, 100, 90, "Gil", true))));
        writer.TryEnqueue(Capture(session, 3, Update(0, false, Value(Item, 8, 7)), Update(1, false, Value(Item, 0, 1))));
        await writer.FlushAsync();
        var first = await reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc, pageSize: 2);
        var rows = await Collect(reader, first); var item = rows.Single(row => row.Asset == Item);
        check(rows.Count == 5 && item.ObservedNet == -2 && item.ComparedValues == 3 && item.BaselineValues == 2 && item.Domains == 2 && item.IsCurrency == false,
            "Raw quantity totals/labels ignored writer ordinals after empty updates or mixed baselines with observed changes.");
        check(rows.Single(row => row.Asset == Zero) is { ObservedNet: 0, ComparedValues: 1 } &&
            rows.Single(row => row.Asset == BaselineOnly) is { ObservedNet: null, ComparedValues: 0, BaselineValues: 1 },
            "Known zero comparison and no comparison/baseline-only became the same value.");
        check(rows.Single(row => row.Asset == Event).ObservedNet == 1 && rows.Single(row => row.Asset == Gil) is { ObservedNet: -10, IsCurrency: true, Name: "Gil" } &&
            item.Name == "before-label" && rows.All(row => row.MissingLabels == 0 && row.GapRecords == 0),
            "Original namespace/currency/name mapping or empty-update ordinal handling failed.");
        check((await reader.QuantityStatisticsAsync(Filter with { ItemId = 42 }, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.Select(row => row.Asset.Namespace).ToHashSet()
            .SetEquals([AssetNamespace.Item, AssetNamespace.EventItem]), "Raw item filter collapsed equal numeric IDs from distinct namespaces.");
        var moveFilter = Filter with { Range = new(At.AddSeconds(3), At.AddSeconds(3).AddTicks(1)), ItemId = Item.Id };
        var move = await reader.QuantityStatisticsAsync(moveFilter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(move.Rows.Single() is { ObservedNet: 0, ComparedValues: 2, BaselineValues: 0 } &&
            (await reader.DashboardAsync(Filter)).Totals.IsEmpty && (await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.IsEmpty,
            "Offsetting internal quantities became income, or raw quantity comparisons disappeared because there was no flow.");
        writer.TryEnqueue(Capture(session, 4, Update(0, false, Value(Item, 999, 6)))); // Deliberate failed-before guard.
        writer.TryEnqueue(Capture(session, 5, new DomainUpdate(Domain(0), 2, true, true, [Value(Item, null, 100, "ZZ-new-label", true)])));
        await writer.FlushAsync();
        var frozen = await Collect(reader, first);
        check(frozen.Single(row => row.Asset == Item) is { Name: "before-label", IsCurrency: false, ObservedNet: -2, GapRecords: 0 },
            "Later Holdings labels/currency, reconciliation or gaps leaked into the frozen historical quantity page.");
        var fresh = await reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var changed = fresh.Rows.Single(row => row.Asset == Item);
        check(changed is { ObservedNet: -2, UnappliedValues: 1, BaselineValues: 3, GapRecords: 1, IsCurrency: null } &&
            fresh.Rows.All(row => row.GapRecords == 1), "Rejected quantities or restarted baselines changed net, hid gaps or invented a consistent currency label.");
        var domainFilter = Filter with { ItemId = Item.Id, Domain = Domain(1).ToString() };
        var domain = await reader.QuantityStatisticsAsync(domainFilter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(domain.Rows.Single() is { ObservedNet: 1, GapRecords: 0, Domains: 1 } &&
            (await reader.QuantityStatisticsAsync(Filter with { Confidence = Confidence.Confirmed }, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.IsEmpty,
            "Quantity location/automatic-confidence filters or conservative domain gap scoping changed meaning.");
        var rejected = await reader.QuantityStatisticsAsync(Filter with { GapsOnly = true }, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(rejected.Rows.Single() is { ObservedNet: null, ComparedValues: 0, UnappliedValues: 1 }, "Rejected-only quantity was treated as an applied/zero comparison.");
        foreach (var period in new[] { StatisticsPeriod.Week, StatisticsPeriod.Month })
            check((await reader.QuantityStatisticsAsync(Filter, period, TimeZoneInfo.Utc)).Rows.Single(row => row.Asset == Item).ObservedNet == -2,
                "Week/month raw quantity aggregation changed net or included reconciliation.");
        var baselineValues = Enumerable.Range(1000, 250).Select(id => Value(new(AssetNamespace.Item, (uint)id), null, 0, id == 1005 ? " =FORMULA(1)\n한글" : "bulk")).ToArray();
        var comparisonValues = baselineValues.Select(value => value with { Before = 0 }).ToArray();
        writer.TryEnqueue(Capture(session, 6, Update(2, true, baselineValues)));
        writer.TryEnqueue(Capture(session, 7, Update(2, false, comparisonValues))); await writer.FlushAsync();
        var paged = await reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var all = await Collect(reader, paged);
        check(paged.Rows.Length == 200 && paged.Next is not null && all.Count == 255 && all.Select(row => (row.FromUtc, row.Asset)).Distinct().Count() == 255,
            "Quantity statistics keyset lost/duplicated rows across the 200-row boundary.");
        writer.TryEnqueue(Capture(session, 8, Update(2, false, Value(new(AssetNamespace.Item, 1000), 0, 5, "later")))); await writer.FlushAsync();
        check((await Collect(reader, paged)).Single(row => row.Asset.Id == 1000).ObservedNet == 0 &&
            (await reader.QuantityStatisticsAsync(Filter with { ItemId = 1000 }, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.Single().ObservedNet == 5,
            "Late quantity changes entered a fixed snapshot or failed the fresh query.");
        var csvPath = Path.Combine(folder, "quantities.csv");
        check(await LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, Filter, paged, csvPath) == 255,
            "Quantity comparison CSV exported only a visible page.");
        var csv = Csv(csvPath); var data = csv.Skip(1).ToArray();
        check(csv[0].Length == 19 && data.All(row => row.Length == 19 && row[2] == paged.Fence.ToString(CultureInfo.InvariantCulture)) &&
            data.Single(row => row[9] == LedgerKeys.Asset(BaselineOnly))[12] == "" &&
            data.Single(row => row[9] == LedgerKeys.Asset(Zero))[12] == "0" &&
            data.Single(row => row[9] == LedgerKeys.Asset(Item))[11] == "" &&
            data.Single(row => row[9] == LedgerKeys.Asset(new(AssetNamespace.Item, 1005)))[10] == "' =FORMULA(1)\n한글",
            "Quantity CSV mixed no comparison/known zero/unknown units or lost formula-safe original labels.");
        await Throws(() => LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, Filter, paged, csvPath), check, "Quantity CSV overwrote an existing output.");
        using (var token = new CancellationTokenSource())
        {
            token.Cancel(); var target = Path.Combine(folder, "cancel.csv");
            await Throws(() => reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc, cancellationToken: token.Token), check, "Quantity query ignored cancellation.");
            await Throws(() => LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, Filter, paged, target, cancellationToken: token.Token), check, "Quantity CSV ignored cancellation.");
            check(!File.Exists(target) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Cancelled quantity CSV leaked partial/visible output.");
        }
        using (var token = new CancellationTokenSource())
        {
            var target = Path.Combine(folder, "mid-cancel.csv");
            await Throws(() => LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, Filter, paged, target,
                new Progress(_ => token.Cancel()), token.Token), check, "Raw quantity CSV ignored mid-page cancellation.");
            check(!File.Exists(target) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Mid-export raw cancellation left partial/published output.");
        }
        await Throws(() => reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc, dataset: Guid.NewGuid()), check, "Foreign quantity dataset accepted.");
        await Throws(() => reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc, revision: Guid.NewGuid()), check, "Old restored quantity revision accepted.");
        var clock = new ZoneClock(TimeZoneInfo.Utc); var browser = new LedgerBrowser(timeProvider: clock);
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation; browser.Refresh(Filter, false); await browser.PendingOperation;
            browser.LoadQuantityStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
            var fence = browser.State.QuantityStatistics!.Fence;
            check(browser.State.Error is null && browser.State.QuantityStatistics.Rows.Length == 200, "Actual raw quantity browser query failed.");
            clock.Zone = TimeZoneInfo.CreateCustomTimeZone("Offline-Raw-KST", TimeSpan.FromHours(9), "Offline KST", "Offline KST");
            browser.NextQuantityStatistics(); await browser.PendingOperation;
            check(browser.State.QuantityStatistics!.Rows.Length == 55 && browser.State.QuantityStatistics.Fence == fence, "Raw quantity next page changed source boundary or size.");
            check(browser.State.QuantityStatistics.TimeZone == TimeZoneInfo.Utc.Id && browser.State.QuantityStatistics.Rows.All(row => row.FromLocal.Offset == TimeSpan.Zero),
                "Raw quantity continuation adopted new current timezone rules instead of its captured calendar.");
            browser.NextQuantityStatistics(first: true); await browser.PendingOperation;
            browser.ExportQuantityStatistics(Path.Combine(folder, "browser.csv")); await browser.PendingOperation;
            check(browser.State.Error is null && File.Exists(Path.Combine(folder, "browser.csv")) && browser.State.CsvProgress is null,
                "Raw quantity browser CSV was not connected or retained completed progress.");
            browser.Refresh(Filter with { ItemId = 42 }, false); await browser.PendingOperation;
            check(browser.State.QuantityStatistics is null && browser.State.Dashboard!.Totals.IsEmpty, "Refreshing raw quantities left stale data or created financial income.");
        }
        finally { await browser.StopAsync(); }
        var oldAsset = new AssetKey(AssetNamespace.Item, 5000);
        writer.TryEnqueue(Capture(session, 9, Update(3, true, Value(oldAsset, null, 100, "old"))) with { ObservedAt = At.AddDays(-200) });
        writer.TryEnqueue(Capture(session, 10, Update(3, false, Value(oldAsset, 100, 80, "old"))) with { ObservedAt = At.AddDays(-200).AddMinutes(1) });
        await writer.FlushAsync();
        var longFilter = Filter with { Range = new(At.AddDays(-260), Filter.Range.ToUtc), ItemId = oldAsset.Id };
        var older = await reader.QuantityStatisticsAsync(longFilter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(older.Rows.IsEmpty && older.OlderWindowToUtc is not null &&
            (await Collect(reader, older, longFilter)).Single() is { ObservedNet: -20, ComparedValues: 1, BaselineValues: 1 },
            "Raw quantity older windows stopped on an empty recent chunk or lost past comparisons.");
        var olderCsv = Path.Combine(folder, "older.csv");
        check(await LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, longFilter, older, olderCsv) == 1 && Csv(olderCsv).Skip(1).Single()[12] == "-20",
            "Raw quantity CSV omitted data beyond its first 128-period window.");
        await writer.DisposeAsync();
        // Format1 allows a nullable original payload. A legacy/missing label must remain
        // explicit instead of borrowing a current Holdings currency flag or a fake zero.
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "UPDATE Observations SET payload=NULL WHERE stable_id=$id", ("$id", new ObservationId(session.Id, "quantity-stat-test", 9).ToString()));
        var missing = await reader.QuantityStatisticsAsync(longFilter, StatisticsPeriod.Day, TimeZoneInfo.Utc, windowToUtc: older.OlderWindowToUtc);
        check(missing.Rows.Single() is { MissingLabels: 1, IsCurrency: null, ObservedNet: -20 }, "Missing original labels silently became complete/current currency metadata.");
        await BenchmarkAsync(Path.Combine(folder, "benchmark"), check);
        Console.WriteLine("Observed quantity net/unknown/baseline/rejection, original labels, frozen pages, CSV and actual browser passed.");
    }

    private static async Task BenchmarkAsync(string folder, Action<bool, string> check)
    {
        const int count = 10000; var session = new LedgerSession(Guid.NewGuid(), Character); var path = Path.Combine(folder, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        writer.TryEnqueue(Capture(session, 1, Update(0, true, Value(Item, null, count, "bench"))));
        for (var i = 1; i <= count; i++)
        {
            if (writer.TryEnqueue(Capture(session, i + 1, Update(0, false, Value(Item, count - i + 1, count - i, "bench")))) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Quantity benchmark overflowed.");
            if (i % 1000 == 0) await writer.FlushAsync();
        }
        await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var before = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
        var result = await reader.QuantityStatisticsAsync(Filter, StatisticsPeriod.Month, TimeZoneInfo.Utc); var elapsed = timer.Elapsed.TotalMilliseconds;
        var delta = GC.GetTotalMemory(true) - before;
        check(result.Rows.Single() is { ObservedNet: -count, ComparedValues: count, BaselineValues: 1, MissingLabels: 0 }, "Representative quantity aggregation lost comparisons or included its baseline.");
        await File.WriteAllTextAsync(Path.Combine(folder, "quantity-statistics-benchmark.json"), JsonSerializer.Serialize(new
        { Observations = count + 1, ComparedValues = count, MonthlyRows = result.Rows.Length, QueryMs = elapsed, ManagedMemoryDeltaBytes = delta,
            WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64, PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
            Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(), Scope = "Synthetic offline quantity read only; not game performance" }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
