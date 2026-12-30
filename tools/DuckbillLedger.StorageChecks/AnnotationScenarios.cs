using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class AnnotationScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9812);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
    private static readonly AssetKey Item = new(AssetNamespace.Item, 4220);
    private static LedgerDomain Domain => new("character", Character.ContentId, 0);
    private static CaptureEnvelope Baseline(LedgerSession session) => new(Character, new(session.Id, "annotation-test", 1),
        DateTimeOffset.UtcNow.AddMinutes(-1), 1, "offline-check/v1", "synthetic original",
        [new(Domain, 1, true, true, [new(Item, "sample", false, null, 10)])], []);
    private static UserAnnotationCommand Edit(DashboardSnapshot snapshot, HistoryItem target, long previous = 0,
        UserClassification category = UserClassification.Other, string note = "메모") =>
        new(Guid.NewGuid(), snapshot.Dataset, snapshot.Revision, target, previous, category, note, DateTimeOffset.UtcNow);
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    {
        try { await action(); } catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or OperationCanceledException)
        { check(true, message); return; }
        check(false, message);
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        await PersistenceAsync(Path.Combine(root, "user-annotations"), check);
        await AtomicityAsync(Path.Combine(root, "annotation-atomicity"), check);
        await QueueAsync(Path.Combine(root, "annotation-queue"), check);
        Console.WriteLine("Append-only user classifications/notes, conflicts/retries, fenced detail/CSV and backup/restore passed.");
    }

    private static async Task PersistenceAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        try
        {
            var original = Baseline(session); writer.TryEnqueue(original);
            writer.TryEnqueue(new(Character, new(session.Id, "annotation-test", 2), original.ObservedAt.AddSeconds(1), 2,
                "offline-check/v1", "synthetic confirmed flow", [],
                [new(Domain, Item, "sample", false, FlowKind.Expenditure, 2, Confidence.Confirmed, true, "synthetic fixture")]));
            await writer.FlushAsync();
            var before = await reader.DashboardAsync(All);
            var target = (await reader.HistoryAsync(All)).Items.Single(i => i.Id == original.Id);
            var untouched = await reader.DetailAsync(target.Commit);
            check(untouched.Annotations is { Items.IsEmpty: true, More: false }, "Legacy detail created a user note or failed without the extension table.");
            var command = Edit(before, target, category: UserClassification.Transfer, note: " \t=HYPERLINK(\"x\")\n한글 메모");
            var first = await LedgerAnnotations.SaveAsync(reader, command, writer);
            check(first.Applied && writer.Status.GapCount == 0 && writer.Status.Accepting, "An active annotation required another writer or invalidated quantity coverage.");
            var repeated = await LedgerAnnotations.SaveAsync(reader, command, writer);
            check(repeated == first, "Same annotation operation produced another persisted revision.");
            var hidden = await reader.DetailAsync(target.Commit, fence: before.Fence);
            var detail = await reader.DetailAsync(target.Commit);
            check(hidden.Annotations!.Items.IsEmpty && detail.Annotations!.Latest is { Classification: UserClassification.Transfer } saved && saved.Note == command.Note,
                "Annotation visibility ignored the saved fence or lost Unicode/newlines.");
            check(detail.Original == untouched.Original || System.Text.Json.JsonSerializer.Serialize(detail.Original) == System.Text.Json.JsonSerializer.Serialize(untouched.Original),
                "Annotation overwrote original quantity evidence.");
            var after = await reader.DashboardAsync(All);
            check(after.Holdings.SequenceEqual(before.Holdings) && after.Coverage.SequenceEqual(before.Coverage) && after.Totals.SequenceEqual(before.Totals),
                "Manual classification changed holdings, coverage or confirmed financial totals.");
            var secondCommand = Edit(after, target, first.Commit, UserClassification.Acquisition, "second");
            var second = await LedgerAnnotations.SaveAsync(reader, secondCommand, writer);
            var stale = await LedgerAnnotations.SaveAsync(reader, Edit(after, target, first.Commit, note: "stale overwrite"), writer);
            check(second.Applied && !stale.Applied && (await reader.DetailAsync(target.Commit)).Annotations!.Latest!.Note == "second",
                "Stale optimistic edit overwrote newer user work.");
            check(!(await LedgerAnnotations.SaveAsync(reader, Edit(after, target, second.Commit) with { Dataset = Guid.NewGuid() }, writer)).Applied &&
                !(await LedgerAnnotations.SaveAsync(reader, Edit(after, target, second.Commit) with { Revision = Guid.NewGuid() }, writer)).Applied,
                "Foreign dataset or restored revision accepted an active queued annotation.");
            check(!(await LedgerAnnotations.SaveAsync(reader, Edit(after, target with { Id = target.Id with { Sequence = 999 } }, second.Commit), writer)).Applied,
                "A commit alone proved the annotation target despite a different stable ID.");
            var competing = await Task.WhenAll(
                LedgerAnnotations.SaveAsync(reader, Edit(after, target, second.Commit, note: "concurrent A"), writer),
                LedgerAnnotations.SaveAsync(reader, Edit(after, target, second.Commit, note: "concurrent B"), writer));
            check(competing.Count(r => r.Applied) == 1, "Two edits with the same previous revision both replaced user interpretation.");
            await Throws(() => LedgerAnnotations.SaveAsync(reader, Edit(after, target, note: new string('x', 513)), writer), check, "Oversized user note accepted.");
            await Throws(() => LedgerAnnotations.SaveAsync(reader, Edit(after, target, note: "bad\0note"), writer), check, "NUL user note accepted.");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel(); var count = writer.Status.Accepted;
                await Throws(() => LedgerAnnotations.SaveAsync(reader, Edit(after, target), writer, cancelled.Token), check, "Pre-admission cancellation accepted an edit.");
                check(writer.Status.Accepted == count, "Cancelled annotation entered the durable queue.");
            }
            var latest = (await reader.DetailAsync(target.Commit)).Annotations!.Latest!;
            var unicode = Edit(after, target, latest.Commit, note: new string('한', 512));
            check((await LedgerAnnotations.SaveAsync(reader, unicode, writer)).Applied &&
                (await reader.DetailAsync(target.Commit)).Annotations!.Latest!.Note.Length == 512, "Maximum Unicode note exceeded capture or SQLite bounds.");
            var backToFormula = Edit(after, target, (await reader.DetailAsync(target.Commit)).Annotations!.Latest!.Commit, UserClassification.Transfer, command.Note);
            var formula = await LedgerAnnotations.SaveAsync(reader, backToFormula, writer);
            var csvPath = Path.Combine(root, "filtered.csv");
            await LedgerDataManagement.ExportCsvAsync(reader, All with { ItemId = Item.Id }, csvPath);
            var csv = await File.ReadAllTextAsync(csvPath);
            check(csv.Contains("user_classification,user_note,user_annotation_commit,user_edited_utc", StringComparison.Ordinal) &&
                csv.Contains("\"Transfer\",\"' \t=HYPERLINK(\"\"x\"\")\n한글 메모\"", StringComparison.Ordinal),
                "Filtered CSV lost attached user metadata or spreadsheet formula protection.");
            var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
            await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline);
            await writer.DisposeAsync();
            check(await LedgerAnnotations.SaveAsync(reader, command) == first, "Retry after closing/new session did not retain the operation's original result.");
            long sessions;
            using (var db = SqliteRuntime.Open(path, false))
            {
                sessions = SqliteRuntime.Long(db, "SELECT count(*) FROM Sessions");
                SqliteRuntime.Execute(db, "UPDATE Sessions SET clean=0"); // Deliberate offline unclean-state fixture.
            }
            var closedBefore = await reader.DashboardAsync(All);
            var closed = await LedgerAnnotations.SaveAsync(reader, Edit(closedBefore, target, formula.Commit, UserClassification.Other, "closed edit"));
            using (var db = SqliteRuntime.Open(path, true))
                check(closed.Applied && SqliteRuntime.Long(db, "SELECT count(*) FROM Sessions") == sessions && SqliteRuntime.Long(db, "SELECT max(clean) FROM Sessions") == 0,
                    "Closed-file metadata edit started/recovered an inventory session or hid unclean shutdown.");
            var closedAfter = await reader.DashboardAsync(All);
            check(closedAfter.Holdings.SequenceEqual(closedBefore.Holdings) && closedAfter.Coverage.SequenceEqual(closedBefore.Coverage),
                "Closed metadata edit changed inventory availability or holdings.");
            var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
            var restored = await LedgerDataManagement.RestoreClosedAsync(reader, preview);
            check((await reader.DetailAsync(target.Commit)).Annotations!.Latest!.Note == command.Note &&
                (await new LedgerReader(restored.PreservedOriginal, Character, LedgerPurpose.Offline).DetailAsync(target.Commit)).Annotations!.Latest!.Note == "closed edit",
                "Restore or preserved original lost annotation revisions.");
            await Throws(() => LedgerAnnotations.SaveAsync(reader, Edit(closedBefore, target, formula.Commit)), check, "Pre-restore revision edited restored data.");
            var restoredSnapshot = await reader.DashboardAsync(All);
            var previous = (await reader.DetailAsync(target.Commit)).Annotations!.Latest!.Commit;
            var clear = await LedgerAnnotations.SaveAsync(reader, Edit(restoredSnapshot, target, previous, UserClassification.None, ""));
            check(clear.Applied && (await reader.DetailAsync(target.Commit)).Annotations!.Latest is { Classification: UserClassification.None, Note: "" },
                "Clearing user interpretation deleted history instead of recording a new revision.");
            previous = clear.Commit;
            for (var i = 0; i < 23; i++) previous = (await LedgerAnnotations.SaveAsync(reader, Edit(restoredSnapshot, target, previous, note: "revision " + i))).Commit;
            var bounded = (await reader.DetailAsync(target.Commit)).Annotations!;
            check(bounded is { Items.Length: LedgerAnnotations.HistoryLimit, More: true } && bounded.Latest!.Note == "revision 22",
                "Detail loaded unbounded user history or silently hid truncation.");
            var browser = new LedgerBrowser();
            try
            {
                browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
                browser.Expand(target.Commit); await browser.PendingOperation;
                browser.SaveAnnotation(target, previous, UserClassification.Conversion, "browser saved"); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Detail?.Annotations?.Latest is { Classification: UserClassification.Conversion, Note: "browser saved" } &&
                    browser.State.Dashboard!.Totals.SequenceEqual(before.Totals), "Actual browser save/read path failed or altered confirmed totals.");
            }
            finally { await browser.StopAsync(); }
            var absent = new LedgerReader(Path.Combine(root, "missing.db"), Character, LedgerPurpose.Offline);
            await Throws(() => LedgerAnnotations.SaveAsync(absent, Edit(restoredSnapshot, target)), check, "Editing a missing saved ledger created a new database.");
            check(!File.Exists(absent.DatabasePath), "Closed edit recreated missing original database.");
        }
        finally { await writer.DisposeAsync(); }
    }

    private static async Task AtomicityAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(session)); await writer.FlushAsync(); }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var snapshot = await reader.DashboardAsync(All); var target = (await reader.HistoryAsync(All)).Items.Single();
        using var db = SqliteRuntime.Open(path, false);
        var capture = LedgerAnnotations.Capture(session, Edit(snapshot, target)); var rolledBack = false;
        try { LedgerWriter.Write(db, session, [new(capture, 0, capture.EstimatedBytes)], [], new() { AfterObservation = _ => throw new IOException("offline annotation rollback") }); }
        catch (IOException) { rolledBack = true; }
        check(rolledBack && LedgerWriter.MaximumCommit(db) == snapshot.Fence &&
            SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN('UserAnnotations','ix_user_annotation_operation')") == 0,
            "User note transaction left a partial observation, extension table or index after rollback.");
    }

    private static async Task QueueAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        var hold = false; using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new LedgerWriteHooks { BeforeTransaction = () => { if (!Volatile.Read(ref hold)) return; entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("offline user edit gate"); } };
        var writer = await LedgerWorkspace.OpenForChecksAsync(path, session, LedgerPurpose.Offline, new(QueueCapacity: 1, BatchSize: 1), hooks);
        try
        {
            writer.TryEnqueue(Baseline(session)); await writer.FlushAsync();
            var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
            var snapshot = await reader.DashboardAsync(All); var target = (await reader.HistoryAsync(All)).Items.Single();
            using var token = new CancellationTokenSource(); Volatile.Write(ref hold, true);
            var accepted = LedgerAnnotations.SaveAsync(reader, Edit(snapshot, target, note: "accepted before cancel"), writer, token.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); token.Cancel();
            await Throws(() => LedgerAnnotations.SaveAsync(reader, Edit(snapshot, target), writer), check, "Full annotation queue accepted unbounded work.");
            check(writer.Status.GapCount == 0 && writer.Status.Rejected == 1, "Rejected user metadata invalidated quantity coverage.");
            release.Set(); var receipt = await accepted;
            check(receipt.Applied && (await reader.DetailAsync(target.Commit)).Annotations!.Latest!.Note == "accepted before cancel",
                "Post-admission cancellation discarded an accepted user write.");
        }
        finally { release.Set(); await writer.DisposeAsync(); }
    }
}
