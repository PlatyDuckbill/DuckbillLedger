using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class HistoricalBalanceScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9861);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 42), Hq = new(AssetNamespace.Item, 42, true), Event = new(AssetNamespace.EventItem, 42);
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryRange Range = new(At.AddDays(1), At.AddDays(9));
    private static LedgerDomain Domain(int container = 0) => new("character", Character.ContentId, container);
    private static BalanceValue Value(AssetKey key, long? before, long after, string name = "original") => new(key, name, false, before, after);
    private static DomainUpdate Update(bool baseline, params BalanceValue[] values) => new(Domain(), 1, baseline, true, [.. values]);
    private static CaptureEnvelope Capture(LedgerSession session, long sequence, double days, params DomainUpdate[] updates) =>
        new(Character, new(session.Id, "historical-balance-test", sequence), At.AddDays(days), sequence, "offline-check/v1", "synthetic historical balance", [.. updates], []);
    private sealed class Progress(Action<StatisticsExportProgress> action) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => action(value); }
    private sealed class ZoneClock(TimeZoneInfo zone) : TimeProvider
    { public TimeZoneInfo Zone = zone; public override TimeZoneInfo LocalTimeZone => Zone; }
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or OperationCanceledException) { check(true, message); return; } check(false, message); }
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(","); var rows = new List<string[]>(); while (!parser.EndOfData) rows.Add(parser.ReadFields()!); return rows;
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "historical-balances"); var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        void Enqueue(CaptureEnvelope e) { if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Historical fixture admission failed."); }
        Enqueue(Capture(session, 1, .5, Update(true, Value(Item, null, 10)), new DomainUpdate(Domain(1), 1, true, true, [Value(Item, null, 900)])));
        Enqueue(Capture(session, 2, 1, Update(false, Value(Item, 10, 8))));
        Enqueue(Capture(session, 3, 2, Update(false, Value(Item, 999, 99))));
        Enqueue(Capture(session, 4, 3, Update(true)));
        Enqueue(Capture(session, 5, 4, Update(false, Value(new(AssetNamespace.Item, 43), 0, 1))));
        Enqueue(Capture(session, 6, 5, Update(false, Value(Item, 0, 22)) with { Verified = false }));
        Enqueue(Capture(session, 7, 6, new DomainUpdate(Domain(4000), 1, true, true, []),
            Update(true, Value(Item, null, 7, " =FORMULA(\"x\")\n한글"), Value(Hq, null, 30), Value(Event, null, 80))));
        Enqueue(Capture(session, 8, 7) with { Flows = [new(Domain(), Item, "flow-only-label", false, FlowKind.Acquisition, 100,
            Confidence.Confirmed, true, "synthetic flow-only evidence")] });
        Enqueue(Capture(session, 9, 7, new DomainUpdate(Domain(1), 1, false, true, [Value(Item, 999, 500)])));
        await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var page = await reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(page.Points.Select(p => p.Quantity).SequenceEqual(new long?[] { 10, 8, null, 0, 0, null, 7, 7, 7 }),
            "Historical pre-window seed, strict boundary, baseline absence, unrelated update, gap or recovery quantities are wrong.");
        check(page.Points[2].Status == HistoricalBalanceStatus.Gap && page.Points[5].Status == HistoricalBalanceStatus.Unverified &&
            page.Points[3] is { Status: HistoricalBalanceStatus.LastKnown, Quantity: 0, IsBaseline: true },
            "History conflated zero with missing/unverified quantities or used a failed-before value.");
        check(page.Points[^1].Name == " =FORMULA(\"x\")\n한글" && page.Points[^1].IsCurrency == false && page.Points[^1].ObservedAt == At.AddDays(6),
            "Flow-only labels or unrelated domains replaced original quantity evidence after an empty update ordinal.");
        check((await reader.HistoricalBalancesAsync(Range, Hq, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points[^1].Quantity == 30 &&
            (await reader.HistoricalBalancesAsync(Range, Event, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points[^1].Quantity == 80,
            "Historical lookup merged exact HQ/namespace identities with equal numeric IDs.");
        check((await reader.HistoricalBalancesAsync(Range, Item, Domain(77), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points.All(p =>
            p is { Quantity: null, Commit: null, Status: HistoricalBalanceStatus.NeverObserved }), "An unobserved domain invented a zero historical balance.");
        Enqueue(Capture(session, 10, 8, Update(false, Value(Item, 7, 6, "later-label")))); await writer.FlushAsync();
        var frozen = await reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc,
            fence: page.Fence, dataset: page.Dataset, revision: page.Revision);
        check(frozen.Points.SequenceEqual(page.Points) && (await reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points[^1].Quantity == 6,
            "Late quantity/label entered the saved history fence or a fresh query failed to see it.");
        foreach (var period in new[] { StatisticsPeriod.Week, StatisticsPeriod.Month })
            check((await reader.HistoricalBalancesAsync(Range, Item, Domain(), period, TimeZoneInfo.Utc)).Points[^1].Quantity == 6,
                "Week/month historical sampling changed the final last-observed balance.");
        var csvPath = Path.Combine(folder, "balances.csv");
        check(await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, page, csvPath) == 9, "Historical CSV did not export all original sample boundaries.");
        var csv = Csv(csvPath); var data = csv.Skip(1).ToArray();
        check(csv[0].Length == 16 && data.All(r => r.Length == 16 && r[2] == page.Fence.ToString(CultureInfo.InvariantCulture)) &&
            data[0][9] == "7" && data[0][13] == "' =FORMULA(\"x\")\n한글" && data.Any(r => r[9] == "0" && r[10] == "LastKnown") &&
            data.Any(r => r[9] == "" && r[10] == "Gap"), "Historical CSV lost exact quantities, unknown/zero distinction, frozen source or safe original text.");
        var before = await File.ReadAllBytesAsync(csvPath);
        await Throws(() => LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, page, csvPath), check, "History CSV overwrote an output.");
        var after = await File.ReadAllBytesAsync(csvPath);
        check(before.SequenceEqual(after) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Failed history CSV publication changed existing bytes or leaked partials.");
        using (var token = new CancellationTokenSource())
        {
            token.Cancel();
            await Throws(() => reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc, cancellationToken: token.Token), check, "History query ignored cancellation.");
            await Throws(() => LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, page, Path.Combine(folder, "cancel.csv"), cancellationToken: token.Token), check, "History CSV ignored pre-query cancellation.");
        }
        using (var token = new CancellationTokenSource())
        {
            var target = Path.Combine(folder, "mid-cancel.csv");
            await Throws(() => LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, page, target, new Progress(_ => token.Cancel()), token.Token), check, "History CSV ignored cancellation before publication.");
            check(!File.Exists(target) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Cancelled history export leaked visible/partial output.");
        }
        await Throws(() => reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc, dataset: Guid.NewGuid()), check, "History accepted foreign dataset.");
        await Throws(() => reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc, revision: Guid.NewGuid()), check, "History accepted a stale restored revision.");
        await Throws(() => reader.HistoricalBalancesAsync(Range, Item, new("character", 100, 0), StatisticsPeriod.Day, TimeZoneInfo.Utc), check, "History accepted another character's domain.");
        var longRange = new HistoryRange(At.AddDays(-270), Range.ToUtc);
        var longPage = await reader.HistoricalBalancesAsync(longRange, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(longPage.Points.Length == 129 && longPage.OlderWindowToUtc is not null, "History exceeded its bounded calendar window or lost older navigation.");
        var longCsv = Path.Combine(folder, "long.csv"); var reports = new List<StatisticsExportProgress>();
        check(await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, longPage, longCsv, new Progress(reports.Add)) == 280,
            "History CSV missed older calendar windows or duplicated shared seed boundaries.");
        var longData = Csv(longCsv).Skip(1).ToArray();
        check(reports.Count == 3 && longData.Select(r => r[7]).Distinct().Count() == 280 &&
            longData.Zip(longData.Skip(1)).All(pair => DateTimeOffset.Parse(pair.First[7], CultureInfo.InvariantCulture) > DateTimeOffset.Parse(pair.Second[7], CultureInfo.InvariantCulture)) &&
            longData[^1][10] == "NeverObserved", "Historical CSV order, seed uniqueness or empty old windows are wrong.");
        var zone = TimeZoneInfo.CreateCustomTimeZone("Offline-History-KST", TimeSpan.FromHours(9), "Offline KST", "Offline KST");
        var clock = new ZoneClock(zone); var browser = new LedgerBrowser(timeProvider: clock);
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(new(longRange, ItemId: 999, Confidence: Confidence.Confirmed, GapsOnly: true), false); await browser.PendingOperation;
            browser.LoadHistoricalBalances(Item, Domain(), StatisticsPeriod.Day); await browser.PendingOperation;
            var original = browser.State.HistoricalBalances!;
            check(browser.State.Error is null && original.Points[^1].Quantity == 6 && original.Asset == Item,
                "History browser used unrelated flow/confidence/gap filters to remove balance evidence.");
            clock.Zone = TimeZoneInfo.Utc; browser.NextHistoricalBalances(); await browser.PendingOperation;
            check(browser.State.HistoricalBalances!.TimeZone == zone.Id && browser.State.HistoricalBalances.Fence == original.Fence &&
                browser.State.HistoricalBalances.Points.All(p => p.AsOfLocal.Offset == TimeSpan.FromHours(9)), "History continuation changed its saved zone or fence.");
            browser.NextHistoricalBalances(first: true); await browser.PendingOperation;
            var target = Path.Combine(folder, "browser.csv"); browser.ExportHistoricalBalances(target); await browser.PendingOperation;
            check(browser.State.Error is null && File.Exists(target) && browser.State.CsvProgress is null && browser.State.Artifact is { Kind: DataArtifactKind.Csv },
                "History browser export did not publish an artifact or clear progress.");
            browser.LoadHistoricalBalances(Item, new("character", 100, 0), StatisticsPeriod.Day); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.HistoricalBalances is null, "Failed history selection retained a previous asset's balance chart.");
            browser.LoadHistoricalBalances(Item, Domain(), StatisticsPeriod.Day); await browser.PendingOperation;
            browser.Refresh(new(Range), false); await browser.PendingOperation;
            check(browser.State.HistoricalBalances is null, "History refresh retained a stale prepared view.");
        }
        finally { await browser.StopAsync(); }
        await writer.DisposeAsync();
        // Only this dedicated synthetic DB is altered to exercise format-1 missing originals and
        // a writer-generated global gap at a reproducible observation time.
        using (var db = SqliteRuntime.Open(path, false))
        {
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=NULL WHERE stable_id=$id", ("$id", new ObservationId(session.Id, "historical-balance-test", 4).ToString()));
            LedgerWriter.WriteGap(db, session, new("*", 100, 1, "synthetic global gap"));
            SqliteRuntime.Execute(db, "UPDATE Observations SET observed=$at WHERE commit_id=(SELECT max(commit_id) FROM Observations)", ("$at", At.AddDays(8.5).UtcTicks));
        }
        var missing = await reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(missing.Points[3] is { Quantity: null, Status: HistoricalBalanceStatus.MissingOriginal } &&
            missing.Points[^1] is { Quantity: null, Status: HistoricalBalanceStatus.Gap }, "Missing empty baseline or a global gap became a known historical quantity.");
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "DROP INDEX ix_decisions_domain");
        check((await reader.HistoricalBalancesAsync(Range, Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points.SequenceEqual(missing.Points),
            "History required optional writer-created indexes to read a closed format-1 file.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        RestoreResult? restored = null; var restoredTarget = Path.Combine(folder, "restored-during-export.csv");
        await Throws(() => LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, missing, restoredTarget,
            new Progress(_ => restored ??= LedgerDataManagement.RestoreClosedAsync(reader, preview).GetAwaiter().GetResult())), check,
            "History CSV published a stale source after an actual final-page restore.");
        check(restored is not null && File.Exists(restored.PreservedOriginal) && !File.Exists(restoredTarget) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(),
            "History restore fixture did not commit/preserve the original or export cleanup failed.");
        await ClockAndDstAsync(folder, check);
        await BenchmarkAsync(folder, check);
        Console.WriteLine("Historical pre-window balances, zero/unknown/gaps, exact identity, frozen calendar/CSV/browser, restore and clock conflicts passed.");
    }

    private static async Task ClockAndDstAsync(string folder, Action<bool, string> check)
    {
        var path = Path.Combine(folder, "clock.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            writer.TryEnqueue(Capture(session, 1, 2, Update(true, Value(Item, null, 10))));
            writer.TryEnqueue(Capture(session, 2, 0, Update(false, Value(Item, 10, 8)))); await writer.FlushAsync();
        }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var page = await reader.HistoricalBalancesAsync(new(At.AddDays(1), At.AddDays(3)), Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(page.Points[0] is { Quantity: null, Status: HistoricalBalanceStatus.ClockConflict } && page.Points[^1].Quantity == 8,
            "Backwards observation time was silently sorted into a fabricated historical quantity.");
        var start = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday);
        var end = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2020, 1, 1), new DateTime(2030, 12, 31), TimeSpan.FromHours(1), start, end);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Offline-History-DST", TimeSpan.FromHours(-5), "Offline DST", "Standard", "Daylight", [rule]);
        var from = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero); var to = from.AddHours(25);
        var dst = await reader.HistoricalBalancesAsync(new(from, to), Item, Domain(), StatisticsPeriod.Day, zone);
        check(dst.Points.Length == 2 && dst.Points[0].AsOfLocal.Offset == TimeSpan.FromHours(-4) && dst.Points[1].AsOfLocal.Offset == TimeSpan.FromHours(-5) &&
            dst.Points[1].AsOfUtc - dst.Points[0].AsOfUtc == TimeSpan.FromHours(25), "History sampling assumed 24-hour DST days or lost boundary offsets.");
    }

    private static async Task BenchmarkAsync(string folder, Action<bool, string> check)
    {
        const int count = 100000; var path = Path.Combine(folder, "benchmark.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            for (var i = 0; i <= count; i++)
            {
                if (writer.TryEnqueue(Capture(session, i + 1, i / 1000.0, Update(i == 0, Value(Item, i == 0 ? null : count - i + 1, count - i)))) != AdmissionResult.Accepted)
                    throw new InvalidOperationException("Historical benchmark overflowed.");
                if (i % 1000 == 0) await writer.FlushAsync();
            }
            await writer.FlushAsync();
        }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
        var page = await reader.HistoricalBalancesAsync(new(At.AddDays(-1), At.AddDays(127)), Item, Domain(), StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var elapsed = timer.Elapsed.TotalMilliseconds; var delta = GC.GetTotalMemory(true) - memory;
        check(page.Points.Length == 129 && page.Points[0].Status == HistoricalBalanceStatus.NeverObserved && page.Points[^1].Quantity == 0,
            "Representative 100001-observation history sampling lost bounded endpoints or known zero.");
        await File.WriteAllTextAsync(Path.Combine(folder, "benchmark.json"), JsonSerializer.Serialize(new
        { Observations = count + 1, Samples = page.Points.Length, QueryMs = elapsed, ManagedMemoryDeltaBytes = delta,
            WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64, Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(),
            Scope = "Synthetic offline exact asset/location calendar samples; not game performance" }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
