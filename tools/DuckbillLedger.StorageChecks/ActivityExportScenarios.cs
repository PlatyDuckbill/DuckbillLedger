using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class ActivityExportScenarios
{
    private sealed class Progress(Action<StatisticsExportProgress> action) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => action(value); }
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9872);
    private static readonly DateTimeOffset At = new(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryFilter All = new(new(At, At.AddDays(1)));
    private static readonly AssetKey Item = new(AssetNamespace.Item, 42), Event = new(AssetNamespace.EventItem, 42), Currency = new(AssetNamespace.Item, 43), Flow = new(AssetNamespace.Item, 44);
    private const string OriginalName = " \t=HYPERLINK(\"x\")\n원본";
    private static LedgerDomain D(int container) => new("character", Character.ContentId, container);
    private static CaptureEnvelope Capture(LedgerSession s, long sequence, params DomainUpdate[] updates) => new(Character,
        new(s.Id, "activity-export-test", sequence), At.AddSeconds(sequence), sequence, "offline-activity-export/v1", "synthetic activity", [.. updates], []);
    private static DomainUpdate Update(int container, bool baseline, int epoch, params BalanceValue[] values) => new(D(container), epoch, baseline, true, [.. values]);
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true }; parser.SetDelimiters(",");
        var result = new List<string[]>(); while (!parser.EndOfData) result.Add(parser.ReadFields()!); return result;
    }
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    {
        try { await action(); } catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or OperationCanceledException)
        { check(true, message); return; }
        check(false, message);
    }
    public static async Task VerifyLinkedAsync(LedgerReader reader, HistoryFilter filter, ActivityPage page, ActivityPage beforeCause, string directory, Action<bool, string> check)
    {
        Directory.CreateDirectory(directory); var path = Path.Combine(directory, "linked.csv");
        await LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, page, path);
        var csv = Csv(path); var row = csv.Skip(1).Single(x => x[3] == "2");
        var commits = JsonSerializer.Deserialize<long[]>(row[19])!; var ids = JsonSerializer.Deserialize<string[]>(row[20])!;
        check(csv.All(x => x.Length == 24) && row[6] == "Confirmed" && row[8] == "ItemUse" && row[15] == "-1" && row[21] == "quantity" &&
            row[10] == "3" && commits.Length == 3 && ids.Length == 3 && commits.Distinct().Count() == 3,
            "Grouped CSV lost explicit quantity/log/cause proof or duplicated their amounts as separate transactions.");
        var detail = await reader.ActivityDetailAsync(2, page.Fence, page.Dataset, page.Revision);
        check(ids.ToHashSet().SetEquals(detail.Records.Select(x => x.Item.Id.ToString())) && commits.ToHashSet().SetEquals(detail.Records.Select(x => x.Item.Commit)),
            "Grouped CSV exported unrelated evidence IDs.");
        var old = Path.Combine(directory, "before-cause.csv");
        await LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, beforeCause, old);
        var raw = Csv(old).Skip(1).Single(x => x[3] == "2");
        check(raw[6] == "Unclassified" && raw[8] == "Unspecified" && raw[10] == "1" && JsonSerializer.Deserialize<long[]>(raw[19])!.Length == 1,
            "Late cause leaked into a frozen grouped CSV.");
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var directory = Path.Combine(root, "activity-export"); var path = Path.Combine(directory, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character); var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        try
        {
            var original = Capture(session, 1, Update(0, true, 1),
                Update(1, true, 1, new BalanceValue(Item, OriginalName, false, null, 0), new BalanceValue(Event, "원본 event", false, null, 3)),
                Update(2, true, 1, new BalanceValue(Item, OriginalName, false, null, 2)));
            writer.TryEnqueue(original); await writer.FlushAsync();
            var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var frozen = await reader.ActivitiesAsync(All);
            writer.TryEnqueue(Capture(session, 2, Update(1, false, 1, new BalanceValue(Item, "future", true, 0, 0), new BalanceValue(Event, "future-event", false, 3, 3)),
                Update(2, false, 1, new BalanceValue(Item, "different future", false, 2, 2))));
            writer.TryEnqueue(Capture(session, 3, Update(1, true, 2, new BalanceValue(Currency, "currency", true, null, 5))));
            writer.TryEnqueue(Capture(session, 4, Update(1, false, 2, new BalanceValue(Currency, "rejected", true, 7, 9))));
            writer.TryEnqueue(Capture(session, 5));
            writer.TryEnqueue(Capture(session, 6) with { Flows = [new(D(1), Flow, "first flow", true, FlowKind.Unknown, 1, Confidence.Unclassified, false, "offline"),
                new(D(1), Flow, "other flow", false, FlowKind.Unknown, 1, Confidence.Unclassified, false, "offline")] });
            await writer.FlushAsync();
            var pinned = (await reader.ActivitiesAsync(All, fence: frozen.Fence, dataset: frozen.Dataset, revision: frozen.Revision)).Items.Single();
            var item = pinned.Amounts.Single(x => x.Asset == Item); var ev = pinned.Amounts.Single(x => x.Asset == Event);
            check(item is { Name: OriginalName, IsCurrency: false, StartingQuantity: 2, Change: null, LabelsComplete: true } &&
                ev is { Name: "원본 event", StartingQuantity: 3, IsCurrency: false, LabelsComplete: true },
                "Frozen grouped history used current Holdings, confused namespaces or mis-mapped empty-update ordinals.");
            var page = await reader.ActivitiesAsync(All);
            check(page.Items.Single(x => x.RootCommit == 2).Amounts.Single(x => x.Asset == Item) is { IsCurrency: null, LabelsComplete: false, Change: 0 } &&
                page.Items.Single(x => x.RootCommit == 6).Amounts.Single() is { IsCurrency: null, LabelsComplete: false, Change: null, FromQuantity: false },
                "Contradictory original or flow-only units silently became a known currency or lost actual zero.");
            check(page.Items.Single(x => x.RootCommit == 4).Amounts.Single() is { Applied: false, Change: null, StartingQuantity: null },
                "Rejected quantity became an applied grouped change.");
            for (var i = 7; i <= 2406; i++)
            {
                if (writer.TryEnqueue(Capture(session, i)) != AdmissionResult.Accepted) throw new IOException("Activity export bulk fixture admission failed.");
                if (i % 100 == 0) await writer.FlushAsync();
            }
            await writer.FlushAsync(); page = await reader.ActivitiesAsync(All);
            writer.TryEnqueue(Capture(session, 2407)); await writer.FlushAsync();
            var progress = new List<StatisticsExportProgress>(); var destination = Path.Combine(directory, "all.csv");
            var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
            var count = await LedgerDataManagement.ExportActivitiesCsvAsync(reader, All, page, destination, new Progress(progress.Add));
            var elapsed = timer.Elapsed.TotalMilliseconds; var delta = GC.GetTotalMemory(true) - memory;
            var csv = Csv(destination);
            check(count == 2408 && csv.Count == 2409 && csv.All(x => x.Length == 24) && progress.Count == 13 && progress[^1].RowsWritten == count &&
                csv.Skip(1).Select(x => x[3]).Distinct().Count() == 2406 && !csv.Skip(1).Any(x => x[3] == "2407"),
                "Grouped CSV was limited to displayed/2000 rows, duplicated pages or included late observations.");
            var originalCsv = csv.Skip(1).Single(x => x[3] == "1" && x[12] == LedgerKeys.Asset(Item));
            var zeroCsv = csv.Skip(1).Single(x => x[3] == "2" && x[12] == LedgerKeys.Asset(Item));
            var evidenceCsv = csv.Skip(1).Single(x => x[3] == "5");
            check(originalCsv[13] == "'" + OriginalName && originalCsv[14] == "0" && originalCsv[15] == "" && originalCsv[16] == "2" &&
                zeroCsv[14] == "" && zeroCsv[15] == "0" && zeroCsv[18] == "0" && evidenceCsv.Skip(12).Take(7).All(string.IsNullOrEmpty) &&
                csv.Skip(1).Single(x => x[3] == "6")[21] == "flow" && originalCsv[21] == "quantity",
                "Grouped CSV lost historical labels, formula defense, baseline/null/zero or empty evidence semantics.");
            await File.WriteAllTextAsync(Path.Combine(directory, "grouped-csv-benchmark.json"), JsonSerializer.Serialize(new
            {
                Observations = 2407, FrozenGroups = 2406, CsvRows = count, Pages = progress.Count, ExportMs = elapsed, ManagedMemoryDeltaBytes = delta,
                WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64, PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
                Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(), Processors = Environment.ProcessorCount,
                Scope = "Synthetic Offline grouped export including disk IO only; not game performance"
            }, new JsonSerializerOptions { WriteIndented = true }));
            await Throws(() => LedgerDataManagement.ExportActivitiesCsvAsync(reader, All, page, destination), check, "Grouped CSV overwrote existing output.");
            using (var token = new CancellationTokenSource())
            {
                var partial = Path.Combine(directory, "midway.csv");
                await Throws(() => LedgerDataManagement.ExportActivitiesCsvAsync(reader, All, page, partial, new Progress(_ => token.Cancel()), token.Token), check,
                    "Mid-export grouped cancellation published output.");
                check(!File.Exists(partial) && !Directory.EnumerateFiles(directory, "*.partial-*").Any(), "Grouped cancellation leaked partial output.");
            }
            var filter = All with { ItemId = 43 }; var filtered = await reader.ActivitiesAsync(filter);
            var filteredPath = Path.Combine(directory, "filtered.csv");
            check(await LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, filtered, filteredPath) == 2 &&
                Csv(filteredPath).Skip(1).All(x => x[12] == LedgerKeys.Asset(Currency)), "Grouped CSV did not apply original item filter.");
            var browser = new LedgerBrowser();
            try
            {
                browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
                for (var i = 0; i < 9; i++) { browser.NextActivities(); await browser.PendingOperation; }
                check(browser.State.Activities.Length == 2000 && browser.State.ActivitiesPage?.Next is not null, "Browser grouped retained-window fixture was not actually full.");
                var target = Path.Combine(directory, "browser.csv"); browser.ExportActivities(target); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Activities.Length == 2000 && Csv(target).Count == 2410 && browser.State.CsvProgress is null,
                    "Browser CSV exported only retained groups or retained stale progress.");
            }
            finally { await browser.StopAsync(); }
            var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(directory, "backup")); await writer.DisposeAsync();
            var single = await reader.ActivitiesAsync(filter); RestoreResult? restored = null; var changed = Path.Combine(directory, "restore.csv");
            await Throws(() => LedgerDataManagement.ExportActivitiesCsvAsync(reader, filter, single, changed, new Progress(_ =>
            {
                var preview = LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory).GetAwaiter().GetResult();
                restored = LedgerDataManagement.RestoreClosedAsync(reader, preview).GetAwaiter().GetResult();
            })), check, "Single-page grouped CSV published after a source restore.");
            check(restored is not null && File.Exists(restored.PreservedOriginal) && !File.Exists(changed) && (await reader.DashboardAsync(All)).Revision != single.Revision,
                "Grouped restore/export fixture did not actually replace source or lost original preservation.");
            using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "UPDATE Observations SET payload=NULL WHERE commit_id=1"); // Legacy/missing-original fixture only.
            var legacy = (await reader.ActivitiesAsync(All)).Items; // First page is recent bulk; narrow original period.
            var historical = await reader.ActivitiesAsync(All with { Range = new(At, At.AddSeconds(2)) });
            check(historical.Items.Single().Amounts.All(x => !x.LabelsComplete && x.IsCurrency is null) &&
                historical.Items.Single().Amounts.Single(x => x.Asset == Item).StartingQuantity == 2,
                "Missing original payload guessed current labels/units or destroyed normalized quantities.");
        }
        finally { await writer.DisposeAsync(); }
        Console.WriteLine("Original grouped labels/units, compatible first22 plus2 presentation CSV fields, >2000rows, fixed proof, cancellation/restore and actual browser passed.");
    }
}
