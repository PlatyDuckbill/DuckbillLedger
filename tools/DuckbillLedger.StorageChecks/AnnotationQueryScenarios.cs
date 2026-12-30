using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class AnnotationQueryScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9831);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
    private static async Task<List<AnnotatedRecord>> Collect(LedgerReader reader, UserAnnotationPage first, HistoryFilter? filter = null)
    {
        var rows = new List<AnnotatedRecord>(); var page = first;
        for (var i = 0; ; i++)
        {
            if (i > 20) throw new InvalidOperationException("Unbounded annotation cursor fixture.");
            rows.AddRange(page.Items); if (page.NextBeforeCommit is null) return rows;
            page = await reader.AnnotationsAsync(filter ?? All, page.Query, page.NextBeforeCommit, page.Fence, page.Dataset, page.Revision);
        }
    }
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or OperationCanceledException) { check(true, message); return; } check(false, message); }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        const int count = 280; var folder = Path.Combine(root, "annotation-query"); var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var seed = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            for (var i = 0; i < count; i++)
            {
                var observed = i == 2 ? DateTimeOffset.UtcNow.AddYears(-1) : DateTimeOffset.UtcNow.AddDays(-1).AddSeconds(i);
                seed.TryEnqueue(new(Character, new(session.Id, "annotation-query-test", i + 1), observed, i, "offline-check/v1", "synthetic original",
                    [], [new(new("character", Character.ContentId, i % 3), new(AssetNamespace.Item, (uint)(1000 + i)), "sample", false,
                        FlowKind.Unknown, 1, Confidence.Unclassified, false, "unclassified synthetic source")]));
            }
            await seed.FlushAsync();
        }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var bytes = await File.ReadAllBytesAsync(path);
        check((await reader.AnnotationsAsync(All, new())).Items.IsEmpty, "Legacy file without extension did not return an empty annotation list.");
        var afterBytes = await File.ReadAllBytesAsync(path);
        check(bytes.SequenceEqual(afterBytes), "Read-only annotation discovery changed a legacy database.");
        await using var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
        var snapshot = await reader.DashboardAsync(All);
        var records = ImmutableArray.CreateBuilder<HistoryItem>();
        var raw = await reader.HistoryAsync(All);
        while (true)
        {
            records.AddRange(raw.Items); if (raw.Next is null) break;
            raw = await reader.HistoryAsync(All, cursor: raw.Next, fence: raw.Fence, dataset: raw.Dataset, revision: raw.Revision);
        }
        var targets = records.OrderBy(r => r.Id.Sequence).ToArray();
        for (var i = 0; i < count; i++)
        {
            var command = new UserAnnotationCommand(Guid.NewGuid(), snapshot.Dataset, snapshot.Revision, targets[i], 0,
                i % 2 == 0 ? UserClassification.Acquisition : UserClassification.Expenditure,
                i == 0 ? " =SUM(1)\nnote_%한글" : "note " + i + " 한글", DateTimeOffset.UtcNow);
            if (writer.TryEnqueue(LedgerAnnotations.Capture(writer.Session, command)) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Bounded fixture note admission failed.");
        }
        await writer.FlushAsync();
        var first = await reader.AnnotationsAsync(All, new());
        check(first.Items.Length == 200 && first.NextBeforeCommit is not null, "Latest user annotation page was unbounded or lost continuation.");
        var all = await Collect(reader, first);
        check(all.Count == count && all.Select(r => r.Record.Commit).Distinct().Count() == count && all.Zip(all.Skip(1)).All(p => p.First.Annotation.Commit > p.Second.Annotation.Commit),
            "Annotation cursor lost/duplicated original targets or changed stable edit ordering.");
        var note0 = all.Single(r => r.Record.Commit == targets[0].Commit);
        var note1 = all.Single(r => r.Record.Commit == targets[1].Commit);
        check((await reader.AnnotationsAsync(All, new(Contains: "_%한글"))).Items.Single().Record.Commit == targets[0].Commit &&
            (await reader.AnnotationsAsync(All, new(Contains: "NOTE"))).Items.IsEmpty, "Note search treated wildcard syntax as patterns or lost case-sensitive literal semantics.");
        var changed = await LedgerAnnotations.SaveAsync(reader, new(Guid.NewGuid(), first.Dataset, first.Revision, targets[0], note0.Annotation.Commit,
            UserClassification.Transfer, "changed", DateTimeOffset.UtcNow), writer);
        var cleared = await LedgerAnnotations.SaveAsync(reader, new(Guid.NewGuid(), first.Dataset, first.Revision, targets[1], note1.Annotation.Commit,
            UserClassification.None, "", DateTimeOffset.UtcNow), writer);
        check(changed.Applied && cleared.Applied, "Query fixture did not update/clear latest user revisions.");
        var frozen = await Collect(reader, first);
        check(frozen.Single(r => r.Record.Commit == targets[0].Commit).Annotation.Note == note0.Annotation.Note &&
            frozen.Single(r => r.Record.Commit == targets[1].Commit).Annotation.Classification == UserClassification.Expenditure,
            "Later edits or clears leaked across the original annotation page fence.");
        var acquisitions = await Collect(reader, await reader.AnnotationsAsync(All, new(UserClassification.Acquisition)));
        check(acquisitions.Count == count / 2 - 1 && acquisitions.All(r => r.Record.Commit != targets[0].Commit),
            "Filtering historical classifications resurrected a changed latest value.");
        var current = await Collect(reader, await reader.AnnotationsAsync(All, new()));
        check(current.Count == count - 1 && !current.Any(r => r.Record.Commit == targets[1].Commit) &&
            (await Collect(reader, await reader.AnnotationsAsync(All, new(IncludeCleared: true)))).Count == count,
            "Clear tombstone resurfaced an old interpretation or was not explicitly queryable.");
        var item = await reader.AnnotationsAsync(All with { ItemId = 1012, Domain = new LedgerDomain("character", Character.ContentId, 0).ToString() }, new());
        check(item.Items.Single().Record.Commit == targets[12].Commit &&
            (await reader.AnnotationsAsync(All with { Confidence = Confidence.Confirmed }, new())).Items.IsEmpty &&
            (await reader.AnnotationsAsync(All with { GapsOnly = true }, new())).Items.IsEmpty,
            "Annotation query changed item/location/automatic-confidence/gap semantics.");
        var recent = All with { Range = new(DateTimeOffset.UtcNow.AddMonths(-3), DateTimeOffset.UtcNow.AddDays(1)) };
        check(!(await Collect(reader, await reader.AnnotationsAsync(recent, new()), recent)).Any(r => r.Record.Commit == targets[2].Commit),
            "Annotation edit time replaced original observation time in the ledger period filter.");
        var csvPath = Path.Combine(folder, "snapshot.csv");
        check(await LedgerDataManagement.ExportAnnotationsCsvAsync(reader, All, first, csvPath) == count,
            "Annotation CSV exported only the visible page instead of the complete fixed snapshot.");
        var csv = await File.ReadAllTextAsync(csvPath);
        check(csv.Contains("\"' =SUM(1)\nnote_%한글\"", StringComparison.Ordinal) && !csv.Contains("\"changed\"", StringComparison.Ordinal),
            "Annotation CSV lost formula/Unicode/newline protection or mixed later edits.");
        await Throws(() => LedgerDataManagement.ExportAnnotationsCsvAsync(reader, All, first, csvPath), check, "Annotation CSV overwrote an existing output.");
        check(csv == await File.ReadAllTextAsync(csvPath) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(),
            "Failed annotation export damaged the original output or left partial artifacts.");
        await Throws(() => reader.AnnotationsAsync(All, new(), dataset: Guid.NewGuid()), check, "Foreign annotation dataset queried.");
        await Throws(() => reader.AnnotationsAsync(All, new(), revision: Guid.NewGuid()), check, "Restored annotation revision queried.");
        await Throws(() => reader.AnnotationsAsync(All, new(Contains: new string('x', 257))), check, "Unbounded note query accepted.");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel(); var cancelledPath = Path.Combine(folder, "cancelled.csv");
            await Throws(() => reader.AnnotationsAsync(All, new(), cancellationToken: cancelled.Token), check, "Annotation query ignored cancellation.");
            await Throws(() => LedgerDataManagement.ExportAnnotationsCsvAsync(reader, All, first, cancelledPath, cancelled.Token), check, "Annotation export ignored cancellation.");
            check(!File.Exists(cancelledPath) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Cancelled metadata export published an incomplete CSV.");
        }
        var browser = new LedgerBrowser(saveAnnotation: (source, command, token) => LedgerAnnotations.SaveAsync(source, command, writer, token));
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(All, false); await browser.PendingOperation;
            browser.LoadAnnotations(new(UserClassification.Transfer)); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.UserAnnotations?.Items.Single().Record.Commit == targets[0].Commit,
                "Actual user annotation browser query was not connected to stored data.");
            browser.ExpandAnnotationTarget(targets[0].Commit); await browser.PendingOperation;
            check(browser.State.Detail?.Annotations?.Latest!.Note == "changed", "Annotation list did not open the original record with its current interpretation.");
            browser.ExportAnnotations(Path.Combine(folder, "browser.csv")); await browser.PendingOperation;
            check(browser.State.Error is null && File.Exists(Path.Combine(folder, "browser.csv")), "Annotation browser export did not publish the selected query.");
            browser.LoadAnnotations(new()); await browser.PendingOperation;
            var fence = browser.State.UserAnnotations!.Fence; browser.NextAnnotations(); await browser.PendingOperation;
            check(browser.State.UserAnnotations!.Items.Length == count - 201 && browser.State.UserAnnotations.Fence == fence,
                "Annotation browser page continuation changed its snapshot or result size.");
            browser.NextAnnotations(first: true); await browser.PendingOperation;
            check(browser.State.UserAnnotations!.Items.Length == 200, "Annotation first page navigation failed.");
            var otherCharacter = new CharacterKey(GameRegion.Korea, 9832); var otherPath = Path.Combine(folder, "other.db");
            await using (var other = await LedgerWorkspace.OpenAsync(otherPath, new(Guid.NewGuid(), otherCharacter), LedgerPurpose.Offline)) { }
            browser.LoadAnnotations(new(Contains: "note")); browser.Open(otherPath, otherCharacter, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.LoadAnnotations(new()); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Character == otherCharacter && browser.State.UserAnnotations!.Items.IsEmpty,
                "Superseded note query leaked private interpretations into another character source.");
        }
        finally { await browser.StopAsync(); }
        check((await reader.DashboardAsync(All)).Totals.IsEmpty, "Manual user classification query promoted unknown flows into financial evidence.");
        Console.WriteLine("Latest-user-annotation filters/search/clears, frozen pages, literal CSV and actual browser source isolation passed.");
    }
}
