using System.Globalization;
using System.Text;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class StatisticsExportScenarios
{
    private sealed class Progress(Action<StatisticsExportProgress> action) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => action(value); }
    private sealed class ZoneClock(TimeZoneInfo zone) : TimeProvider
    { public TimeZoneInfo Zone = zone; public override TimeZoneInfo LocalTimeZone => Zone; }
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9841);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Offline-CSV-KST", TimeSpan.FromHours(9), "Offline KST", "Offline KST");
    private static DateTimeOffset At(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
    private static readonly HistoryFilter Filter = new(new(At("2025-01-01T00:00:00Z"), At("2026-11-03T15:00:00Z")));
    private static CaptureEnvelope Flow(LedgerSession session, int sequence, uint item, DateTimeOffset at, string name = "sample") =>
        new(Character, new(session.Id, "statistics-export-test", sequence), at, sequence, "offline-check/v1", "synthetic export",
            [], [new(new("character", Character.ContentId, 2000), new(AssetNamespace.Item, item), name, item == 1,
                FlowKind.Acquisition, 1, Confidence.Confirmed, true, "synthetic flow")]);
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or OperationCanceledException) { check(true, message); return; } check(false, message); }
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(","); var rows = new List<string[]>();
        while (!parser.EndOfData) rows.Add(parser.ReadFields()!);
        return rows;
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "statistics-export"); var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            for (var i = 1; i <= 305; i++)
                writer.TryEnqueue(Flow(session, i, (uint)i, At("2026-11-03T00:00:00Z"), i == 42 ? " \t=HYPERLINK(\"x\")\n한글" : "sample " + i));
            writer.TryEnqueue(Flow(session, 306, 777, At("2025-01-01T12:00:00Z")));
            await writer.FlushAsync();
        }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var snapshot = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, Zone);
        check(snapshot.Rows.Length == 200 && snapshot.Next is not null && snapshot.OlderWindowToUtc is not null &&
            TimeZoneInfo.FromSerializedString(snapshot.CalendarRules).HasSameRules(Zone) && snapshot.Rows.All(r => r.FromLocal.Offset == TimeSpan.FromHours(9)),
            "Statistics did not capture its actual calendar rules/local labels and bounded continuation.");
        var csvPath = Path.Combine(folder, "all.csv"); var reports = new List<StatisticsExportProgress>(); var inserted = false;
        var progress = new Progress(value =>
        {
            reports.Add(value);
            if (inserted) return; inserted = true;
            // Owned offline writer between read transactions. The late historical record must
            // remain outside the original fence even while the export traverses older windows.
            var next = new LedgerSession(Guid.NewGuid(), Character);
            var writer = LedgerWorkspace.OpenAsync(path, next, LedgerPurpose.Offline).GetAwaiter().GetResult();
            try { writer.TryEnqueue(Flow(next, 1, 50000, At("2025-01-01T12:00:00Z"))); writer.FlushAsync().GetAwaiter().GetResult(); }
            finally { writer.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        });
        check(await LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, snapshot, csvPath, progress) == 306,
            "Statistics CSV exported only the visible page/window or included a late observation.");
        check(inserted && (await reader.StatisticsAsync(Filter with { ItemId = 50000 }, StatisticsPeriod.Month, Zone)).Rows.Sum(row => row.Confirmed.Acquired) == 1,
            "Late-record fence fixture did not actually commit its competing historical observation.");
        var csv = Csv(csvPath); var data = csv.Skip(1).ToArray();
        check(csv[0].Length == 23 && data.Length == 306 && data.All(row => row.Length == 23 && row[0] == snapshot.Dataset.ToString("N") &&
            row[1] == snapshot.Revision.ToString("N") && row[2] == snapshot.Fence.ToString(CultureInfo.InvariantCulture) && row[3] == "Day" && row[4] == Zone.Id),
            "Statistics CSV metadata, row width or complete snapshot count was inconsistent.");
        check(data.Sum(row => long.Parse(row[13], CultureInfo.InvariantCulture)) == 306 &&
            data.All(row => row[14] == "0" && row[17] == "0" && row[21] == "0" && row[22] == "0") &&
            !data.Any(row => row[9] == LedgerKeys.Asset(new(AssetNamespace.Item, 50000))),
            "CSV amounts disagreed with complete confirmed flow totals or mixed later commits.");
        check(data.Single(row => row[9] == LedgerKeys.Asset(new(AssetNamespace.Item, 42)))[10] == "' \t=HYPERLINK(\"x\")\n한글" &&
            data.All(row => DateTimeOffset.Parse(row[7], CultureInfo.InvariantCulture).Offset == TimeSpan.FromHours(9)),
            "Statistics CSV lost formula/quote/newline/Unicode protection or source local offsets.");
        check(reports.Count > 2 && reports[^1].RowsWritten == 306 && reports[^1].PagesRead == reports.Count &&
            reports.Zip(reports.Skip(1)).All(pair => pair.Second.RowsWritten >= pair.First.RowsWritten),
            "CSV progress did not cover all pages/older windows monotonically.");
        var before = await File.ReadAllBytesAsync(csvPath);
        await Throws(() => LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, snapshot, csvPath), check, "Statistics CSV overwrote existing output.");
        var after = await File.ReadAllBytesAsync(csvPath);
        check(before.SequenceEqual(after) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Failed CSV publish changed existing bytes or left partials.");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel(); var target = Path.Combine(folder, "pre-cancel.csv");
            await Throws(() => LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, snapshot, target, cancellationToken: cancelled.Token), check, "Statistics export ignored pre-query cancellation.");
            check(!File.Exists(target), "Cancelled statistics export published output.");
        }
        using (var cancelled = new CancellationTokenSource())
        {
            var target = Path.Combine(folder, "mid-cancel.csv");
            await Throws(() => LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, snapshot, target,
                new Progress(_ => cancelled.Cancel()), cancelled.Token), check, "Statistics export ignored cancellation after writing its first page.");
            check(!File.Exists(target) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Mid-export cancellation left a partial/visible CSV.");
        }
        var empty = await reader.StatisticsAsync(Filter with { ItemId = 999999 }, StatisticsPeriod.Month, Zone);
        var emptyPath = Path.Combine(folder, "empty.csv");
        check(await LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter with { ItemId = 999999 }, empty, emptyPath) == 0 && Csv(emptyPath).Count == 1,
            "An unobserved/empty statistics query invented a row or a zero balance in CSV.");
        await Throws(() => LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, snapshot with { TimeZone = "different" }, Path.Combine(folder, "wrong-calendar.csv")),
            check, "Mismatched calendar snapshot exported.");
        await Throws(() => LedgerDataManagement.ExportStatisticsCsvAsync(reader, Filter, snapshot with { Revision = Guid.NewGuid() }, Path.Combine(folder, "wrong-revision.csv")),
            check, "Stale revision statistics exported.");
        var clock = new ZoneClock(Zone); var browser = new LedgerBrowser(timeProvider: clock);
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(Filter, false); await browser.PendingOperation;
            browser.LoadStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
            var original = browser.State.Statistics!;
            clock.Zone = TimeZoneInfo.Utc; browser.NextStatistics(); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Statistics!.TimeZone == Zone.Id && browser.State.Statistics.Fence == original.Fence &&
                browser.State.Statistics.Rows.All(row => row.FromLocal.Offset == TimeSpan.FromHours(9)),
                "Statistics continuation changed calendar rules when the current local zone changed.");
            var browserPath = Path.Combine(folder, "browser.csv"); browser.ExportStatistics(browserPath); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.CsvProgress is null && browser.State.Artifact is { Kind: DataArtifactKind.Csv } &&
                Csv(browserPath).Skip(1).All(row => row[4] == Zone.Id), "Browser statistics export was not connected or lost pinned calendar/progress/result.");
            browser.LoadStatistics(StatisticsPeriod.Day, refresh: true); await browser.PendingOperation;
            check(browser.State.Statistics?.TimeZone == TimeZoneInfo.Utc.Id, "Explicit statistics refresh did not adopt the new local calendar.");
        }
        finally { await browser.StopAsync(); }
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        var shortFilter = Filter with { ItemId = 1, Range = new(At("2026-11-02T15:00:00Z"), At("2026-11-03T15:00:00Z")) };
        var shortPage = await reader.StatisticsAsync(shortFilter, StatisticsPeriod.Day, Zone);
        var restored = false; RestoreResult? restoreResult = null; var guardedPath = Path.Combine(folder, "restored-during-export.csv");
        await Throws(() => LedgerDataManagement.ExportStatisticsCsvAsync(reader, shortFilter, shortPage, guardedPath,
            new Progress(_ => { if (restored) return; restoreResult = LedgerDataManagement.RestoreClosedAsync(reader, preview).GetAwaiter().GetResult(); restored = true; })),
            check, "Single-page statistics CSV published after its source was restored during progress.");
        check(restored && restoreResult is not null && File.Exists(restoreResult.PreservedOriginal) &&
            (await reader.DashboardAsync(Filter)).Revision != shortPage.Revision && !File.Exists(guardedPath) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(),
            "Post-read source revision guard missed restore or leaked a partial export.");
        await DstAsync(folder, check);
        Console.WriteLine("Full statistics CSV, frozen rules/fence, multi-window progress, formula protection, cancel/restore and browser export passed.");
    }

    private static async Task DstAsync(string folder, Action<bool, string> check)
    {
        var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
        var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2030, 12, 31), TimeSpan.FromHours(1), start, end);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Offline-CSV-DST", TimeSpan.FromHours(-5), "Offline DST", "Standard", "Daylight", [rule]);
        var path = Path.Combine(folder, "dst.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            writer.TryEnqueue(Flow(session, 1, 1, At("2026-11-01T04:01:00Z")));
            writer.TryEnqueue(Flow(session, 2, 1, At("2026-11-02T04:30:00Z"))); await writer.FlushAsync();
        }
        var filter = new HistoryFilter(new(At("2026-11-01T04:00:00Z"), At("2026-11-02T05:00:00Z")));
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var page = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, zone);
        check(TimeZoneInfo.FromSerializedString(page.CalendarRules).HasSameRules(zone) && page.Rows.Single().FromLocal.Offset == TimeSpan.FromHours(-4) &&
            page.Rows.Single().ToLocal.Offset == TimeSpan.FromHours(-5), "DST snapshot lost the differing offsets at its 25-hour day boundaries.");
        var csvPath = Path.Combine(folder, "dst.csv"); await LedgerDataManagement.ExportStatisticsCsvAsync(reader, filter, page, csvPath);
        var row = Csv(csvPath).Skip(1).Single();
        check(row[4] == zone.Id && row[13] == "2" && DateTimeOffset.Parse(row[6], CultureInfo.InvariantCulture) - DateTimeOffset.Parse(row[5], CultureInfo.InvariantCulture) == TimeSpan.FromHours(25) &&
            DateTimeOffset.Parse(row[7], CultureInfo.InvariantCulture).Offset == TimeSpan.FromHours(-4) && DateTimeOffset.Parse(row[8], CultureInfo.InvariantCulture).Offset == TimeSpan.FromHours(-5),
            "Statistics CSV recomputed a captured DST day with current local rules or assumed 24 hours.");
    }
}
