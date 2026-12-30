using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class AnnotationComparisonScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9867);
    private static readonly DateTimeOffset At = new(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 42);
    private static readonly HistoryFilter All = new(new(At, At.AddDays(1)));
    private static LedgerDomain Domain(int container = 0) => new("character", Character.ContentId, container);
    private static CaptureEnvelope Capture(LedgerSession session, int sequence, long? before, long after, bool baseline = false,
        Confidence? confidence = null, int epoch = 1, bool empty = false, int container = 0) => new(Character, new(session.Id, "comparison-test", sequence),
        At.AddSeconds(sequence), sequence, "offline-comparison/v1", "synthetic comparison",
        [new(Domain(container), epoch, baseline, true, empty ? [] : [new(Item, "offline", false, before, after)])],
        confidence is { } c ? [new(Domain(), Item, "offline", false, FlowKind.Acquisition, 2, c, true, "synthetic flow", ReceiptId: Guid.NewGuid())] : []);
    private static UserAnnotationCommand Edit(DashboardSnapshot view, HistoryItem target, UserClassification category, string note, long previous = 0) =>
        new(Guid.NewGuid(), view.Dataset, view.Revision, target, previous, category, note, At.AddDays(5));
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    {
        try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or OperationCanceledException)
        { check(true, message); return; }
        check(false, message);
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var directory = Path.Combine(root, "annotation-comparison"); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            foreach (var capture in new[] { Capture(session, 1, null, 0, true), Capture(session, 2, 0, 2, confidence: Confidence.Confirmed),
                Capture(session, 3, 2, 1, confidence: Confidence.Estimated), Capture(session, 4, 9, 0),
                Capture(session, 5, null, 1, true, epoch: 2), Capture(session, 6, 1, 1, epoch: 2),
                Capture(session, 7, null, 0, true, empty: true, container: 1) })
                if (writer.TryEnqueue(capture) != AdmissionResult.Accepted) throw new IOException("Comparison fixture admission failed.");
            await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
            var view = await reader.DashboardAsync(All); var originals = (await reader.HistoryAsync(All)).Items.OrderBy(x => x.Commit).ToArray();
            check((await reader.AnnotationComparisonAsync(All, new())).Rows.IsEmpty, "Legacy file without annotation table failed empty comparison.");
            var categories = new[] { UserClassification.Acquisition, UserClassification.Transfer, UserClassification.Transfer, UserClassification.Expenditure,
                UserClassification.None, UserClassification.Other, UserClassification.Other };
            var notes = new[] { "\t=1,\nquoted\"", "move", "move", "gap", "note-only", "", "" };
            var edits = new UserAnnotationReceipt[7];
            for (var i = 0; i < originals.Length; i++)
                edits[i] = await LedgerAnnotations.SaveAsync(reader, Edit(view, originals[i], categories[i], notes[i]), writer);
            await LedgerAnnotations.SaveAsync(reader, Edit(view, originals[5], UserClassification.None, "", edits[5].Commit), writer);
            var summary = await reader.AnnotationComparisonAsync(All, new());
            check(summary.Rows.Length == 6 && summary.Rows.Sum(x => x.Records) == 6 && summary.Rows.Sum(x => x.WithNote) == 5,
                "Latest classification comparison double-counted revisions or cleared values.");
            var rejected = summary.Rows.Single(x => x.Classification == UserClassification.Expenditure);
            var baseline = summary.Rows.Single(x => x.Classification == UserClassification.Acquisition);
            var confirmed = summary.Rows.Single(x => x.OriginalConfidence == Confidence.Confirmed);
            var estimated = summary.Rows.Single(x => x.OriginalConfidence == Confidence.Estimated);
            check(rejected is { WithGap: 1, WithUnappliedQuantity: 1, WithAppliedComparison: 0 } &&
                baseline is { WithAppliedBaselineValue: 1, WithAppliedComparison: 0, OriginalConfidence: Confidence.Unclassified } &&
                confirmed is { Classification: UserClassification.Transfer, WithAppliedComparison: 1 } && estimated.WithAppliedComparison == 1,
                "Quality flags promoted rejected/baseline quantities or original automatic confidence.");
            check(summary.Rows.Single(x => x.Classification == UserClassification.Other).WithAppliedBaselineValue == 0 &&
                summary.Rows.Single(x => x.Classification == UserClassification.None).WithNote == 1,
                "Empty baseline fabricated a value or note-only interpretation was hidden.");
            var unchanged = await reader.DashboardAsync(All);
            check(unchanged.Holdings.SequenceEqual(view.Holdings) && unchanged.Totals.SequenceEqual(view.Totals) &&
                unchanged.Totals.Single().Acquired == 2, "Comparison/user transfer category altered confirmed income or holdings.");
            check((await reader.AnnotationComparisonAsync(All, new(IncludeCleared: true))).Rows.Sum(x => x.Records) == 7,
                "Comparison include-cleared filter did not match annotation list semantics.");
            var annotations = await reader.AnnotationsAsync(All, new(), pageSize: 1);
            var total = 0; var page = annotations;
            do
            {
                total += page.Items.Length;
                if (page.NextBeforeCommit is null) break;
                page = await reader.AnnotationsAsync(All, page.Query, beforeCommit: page.NextBeforeCommit, fence: page.Fence, pageSize: 1);
            } while (true);
            check(total == summary.Rows.Sum(x => x.Records) && annotations.Items.Length == 1, "Comparison used only the displayed annotation page.");
            check((await reader.AnnotationComparisonAsync(All, new(UserClassification.Transfer))).Rows.Sum(x => x.Records) == 2 &&
                (await reader.AnnotationComparisonAsync(All, new(Contains: "move"))).Rows.Sum(x => x.Records) == 2 &&
                (await reader.AnnotationComparisonAsync(All, new(Contains: "Move"))).Rows.IsEmpty,
                "Comparison classification or literal case-sensitive note filter drifted from list.");
            check((await reader.AnnotationComparisonAsync(All with { ItemId = 42 }, new())).Rows.Sum(x => x.Records) == 5 &&
                (await reader.AnnotationComparisonAsync(All with { ItemId = 999 }, new())).Rows.IsEmpty &&
                (await reader.AnnotationComparisonAsync(All with { Domain = Domain(1).ToString() }, new())).Rows.Single().Classification == UserClassification.Other,
                "Comparison original item/location filters ignored the empty-domain decision.");
            check((await reader.AnnotationComparisonAsync(All with { Confidence = Confidence.Confirmed }, new())).Rows.Single().Classification == UserClassification.Transfer &&
                (await reader.AnnotationComparisonAsync(All with { GapsOnly = true }, new())).Rows.Single().Classification == UserClassification.Expenditure &&
                (await reader.AnnotationComparisonAsync(All with { Range = new(At.AddSeconds(2), At.AddSeconds(3)) }, new())).Rows.Sum(x => x.Records) == 1,
                "Comparison changed original confidence, gap or inclusive/exclusive period meaning.");
            var late = await LedgerAnnotations.SaveAsync(reader, Edit(view, originals[1], UserClassification.Acquisition, "changed", edits[1].Commit), writer);
            var pinned = await reader.AnnotationComparisonAsync(All, summary.Query, summary.Fence, summary.Dataset, summary.Revision);
            check(late.Applied && pinned.Rows.SequenceEqual(summary.Rows) &&
                (await reader.AnnotationComparisonAsync(All, new(UserClassification.Acquisition))).Rows.Sum(x => x.Records) == 2,
                "A real late edit leaked into the saved comparison or was absent from fresh source.");
            var formulaSummary = await reader.AnnotationComparisonAsync(All, new(Contains: "\t="));
            var csvPath = Path.Combine(directory, "comparison.csv");
            check(await LedgerDataManagement.ExportAnnotationComparisonCsvAsync(reader, All, formulaSummary, csvPath) == 1, "Comparison CSV count mismatch.");
            using (var parser = new TextFieldParser(csvPath, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true })
            {
                parser.SetDelimiters(","); var header = parser.ReadFields()!; var row = parser.ReadFields()!;
                check(header.Length == 20 && row.Length == 20 && row[6] == "'\t=" && row[8] == "Acquisition" && row[9] == "Unclassified" && row[10] == "1" && parser.EndOfData,
                    "Comparison CSV lost applied filters, formula protection or original category/counts.");
            }
            await Throws(() => LedgerDataManagement.ExportAnnotationComparisonCsvAsync(reader, All, formulaSummary, csvPath), check, "Comparison CSV overwrote existing file.");
            using (var token = new CancellationTokenSource())
            {
                token.Cancel(); var output = Path.Combine(directory, "cancelled.csv");
                await Throws(() => LedgerDataManagement.ExportAnnotationComparisonCsvAsync(reader, All, summary, output, token.Token), check, "Cancelled comparison CSV published.");
                check(!File.Exists(output) && !Directory.EnumerateFiles(directory, "*.partial-*").Any(), "Comparison cancellation leaked partial files.");
            }
            await Throws(() => reader.AnnotationComparisonAsync(All, new(), dataset: Guid.NewGuid()), check, "Foreign comparison dataset accepted.");
            await Throws(() => reader.AnnotationComparisonAsync(All, new(), revision: Guid.NewGuid()), check, "Foreign comparison revision accepted.");
            await Throws(() => reader.AnnotationComparisonAsync(All, new(Contains: "bad\0")), check, "Invalid comparison note filter accepted.");
            var browser = new LedgerBrowser();
            try
            {
                browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
                browser.LoadAnnotations(new()); await browser.PendingOperation;
                browser.LoadAnnotationComparison(); await browser.PendingOperation;
                var originalSummary = browser.State.AnnotationComparison!;
                check(browser.State.Error is null && originalSummary.Fence == browser.State.UserAnnotations!.Fence && originalSummary.Rows.Sum(x => x.Records) == 6,
                    "Browser comparison did not share applied annotation query/fence.");
                browser.NextAnnotations(first: true); await browser.PendingOperation;
                check(browser.State.AnnotationComparison == originalSummary, "Paging invalidated comparison in unchanged frozen query.");
                browser.ExportAnnotationComparison(Path.Combine(directory, "browser.csv")); await browser.PendingOperation;
                check(browser.State.Error is null && File.Exists(browser.State.Artifact?.Path), "Browser comparison CSV path failed.");
                browser.LoadAnnotations(new(UserClassification.Transfer)); await browser.PendingOperation;
                check(browser.State.AnnotationComparison is null, "New annotation query retained stale comparison.");
                browser.LoadAnnotationComparison(); await browser.PendingOperation;
                browser.CreateOffline(Path.Combine(directory, "other-source")); await browser.PendingOperation;
                check(browser.State.AnnotationComparison is null, "Source change retained foreign comparison.");
            }
            finally { await browser.StopAsync(); }
        }
        await BenchmarkAsync(Path.Combine(root, "annotation-comparison-benchmark"), check);
        Console.WriteLine("Latest user category versus original confidence counts, quality flags, fixed query/CSV and browser passed.");
    }
    private static async Task BenchmarkAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        for (var i = 1; i <= 10000; i++)
        {
            if (writer.TryEnqueue(Capture(session, i, i == 1 ? null : 0, 0, i == 1)) != AdmissionResult.Accepted) throw new IOException("Comparison benchmark original admission failed.");
            if (i % 100 == 0) await writer.FlushAsync();
        }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var view = await reader.DashboardAsync(All);
        for (var i = 1; i <= 10000; i++)
        {
            var original = new HistoryItem(i, new(session.Id, "comparison-test", i), At.AddSeconds(i), i == 1 ? "Baseline" : "Observation", "synthetic comparison", Confidence.Unclassified, 1, 0, false);
            var capture = LedgerAnnotations.Capture(session, Edit(view, original, (UserClassification)(i % 6), "benchmark"));
            if (writer.TryEnqueue(capture) != AdmissionResult.Accepted) throw new IOException("Comparison benchmark annotation admission failed.");
            if (i % 100 == 0) await writer.FlushAsync();
        }
        var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
        var summary = await reader.AnnotationComparisonAsync(All, new()); var elapsed = timer.Elapsed.TotalMilliseconds;
        var delta = GC.GetTotalMemory(true) - memory;
        check(summary.Rows.Length == 6 && summary.Rows.Sum(x => x.Records) == 10000 && summary.Rows.Sum(x => x.WithAppliedComparison) == 9999 &&
            summary.Rows.Sum(x => x.WithAppliedBaselineValue) == 1, "10k annotated records were truncated, duplicated or promoted known zero in comparison.");
        await File.WriteAllTextAsync(Path.Combine(root, "annotation-comparison-benchmark.json"), JsonSerializer.Serialize(new
        {
            Observations = writer.Status.LastCommit, AnnotatedRecords = 10000, MatrixRows = summary.Rows.Length, QueryMs = elapsed,
            ManagedMemoryDeltaBytes = delta, WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64, PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
            Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(), Processors = Environment.ProcessorCount,
            Scope = "Synthetic Offline user classification counts only; not game performance"
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
