using System.Text;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class UserLinkScenarios
{
    private sealed class Progress(Action<StatisticsExportProgress> action) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => action(value); }
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9862);
    private static readonly DateTimeOffset At = new(2026, 11, 3, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryFilter All = new(new(At, At.AddDays(1)));
    private static LedgerDomain Domain => new("character", Character.ContentId, 0);
    private static CaptureEnvelope Original(LedgerSession session, long sequence) => new(Character, new(session.Id, "user-link-test", sequence),
        At.AddSeconds(sequence), sequence, "offline-link-test/v1", "synthetic original",
        [new(Domain, 1, sequence == 1, true, [new(new(AssetNamespace.Item, 42), "offline", false, sequence == 1 ? null : 10, 10)])], []);
    private static UserLinkCommand Edit(DashboardSnapshot snapshot, HistoryItem a, HistoryItem b, long previous = 0, bool active = true, string note = "사용자 연결") =>
        new(Guid.NewGuid(), snapshot.Dataset, snapshot.Revision, a, b, previous, UserLinkKind.Transfer, active, note, At.AddDays(5));
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    {
        try { await action(); }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        { check(true, message); return; }
        check(false, message);
    }
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { HasFieldsEnclosedInQuotes = true };
        parser.SetDelimiters(","); var rows = new List<string[]>();
        while (!parser.EndOfData) rows.Add(parser.ReadFields()!);
        return rows;
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        await PersistenceAsync(Path.Combine(root, "user-links"), check);
        await AtomicityAsync(Path.Combine(root, "user-link-atomicity"), check);
        await QueueAsync(Path.Combine(root, "user-link-queue"), check);
        await BenchmarkAsync(Path.Combine(root, "user-link-benchmark"), check);
        Console.WriteLine("Append-only record links/unlink audit, fixed query/CSV, conflicts, queue, backup/restore and actual browser passed.");
    }
    private static async Task PersistenceAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        try
        {
            for (var i = 1; i <= 252; i++) if (writer.TryEnqueue(Original(session, i)) != AdmissionResult.Accepted) throw new IOException("Link fixture admission failed.");
            await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
            var snapshot = await reader.DashboardAsync(All); var originals = new List<HistoryItem>();
            var history = await reader.HistoryAsync(All);
            originals.AddRange(history.Items);
            history = await reader.HistoryAsync(All, cursor: history.Next, fence: history.Fence); originals.AddRange(history.Items);
            originals.Sort((a, b) => a.Commit.CompareTo(b.Commit)); var a = originals[0]; var b = originals[1]; var c = originals[2];
            check((await reader.LinksAsync(All, new())).Items.IsEmpty && (await reader.PrepareLinkAsync(a, b, snapshot.Dataset, snapshot.Revision, snapshot.Fence)).Previous is null,
                "Legacy file without link table did not return empty read-only views.");
            var originalDetail = await reader.DetailAsync(a.Commit);
            var wrongCharacter = new LedgerReader(path, new(Character.Region, Character.ContentId + 1), LedgerPurpose.Offline);
            await Throws(() => LedgerUserLinks.SaveAsync(wrongCharacter, Edit(snapshot, a, b), writer), check, "Foreign character writer accepted a link request.");
            var otherPath = Path.Combine(root, "other.db");
            await using (var other = await LedgerWorkspace.OpenAsync(otherPath, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
                await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, b), other), check, "Different selected file accepted a link through another writer.");
            var command = Edit(snapshot, a, b, note: " \t=HYPERLINK(\"x\")\n한글 연결");
            var first = await LedgerUserLinks.SaveAsync(reader, command, writer);
            check(first.Applied && await LedgerUserLinks.SaveAsync(reader, command with { First = b, Second = a }, writer) == first,
                "Reversed endpoints or same operation were not canonical/idempotent.");
            var frozen = await reader.LinksAsync(All, new(), fence: snapshot.Fence);
            var pair = await reader.PrepareLinkAsync(b, a, snapshot.Dataset, snapshot.Revision, writer.Status.LastCommit);
            check(frozen.Items.IsEmpty && pair.Previous?.Commit == first.Commit && pair.First == a && pair.Second == b && pair.History.Length == 1,
                "Pair normalization, fixed fence or stored endpoint identity failed.");
            var linked = await reader.DashboardAsync(All);
            check(linked.Holdings.SequenceEqual(snapshot.Holdings) && linked.Totals.SequenceEqual(snapshot.Totals) && linked.Coverage.SequenceEqual(snapshot.Coverage) &&
                (await reader.DetailAsync(a.Commit)).Original!.Evidence == originalDetail.Original!.Evidence,
                "User relationship changed financial evidence, holdings, coverage or original payload.");
            var competing = await Task.WhenAll(LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, b, first.Commit, note: "A"), writer),
                LedgerUserLinks.SaveAsync(reader, Edit(snapshot, b, a, first.Commit, note: "B"), writer));
            check(competing.Count(r => r.Applied) == 1 && competing.Count(r => !r.Applied) == 1,
                "Concurrent edits of the same unordered pair both replaced the latest version.");
            var latest = competing.Single(r => r.Applied);
            var unlinked = await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, b, latest.Commit, active: false), writer);
            check(unlinked.Applied && (await reader.LinksAsync(All, new())).Items.IsEmpty &&
                (await reader.LinksAsync(All, new(true))).Items.Single().Active == false &&
                (await reader.LinksAsync(All, new(), fence: first.Commit)).Items.Single().Commit == first.Commit,
                "Unlink resurrected an older active edit or altered a frozen snapshot.");
            var relink = await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, b, unlinked.Commit, note: command.Note), writer);
            check(relink.Applied && (await reader.PrepareLinkAsync(a, b, snapshot.Dataset, snapshot.Revision, writer.Status.LastCommit)).History.Length == 4,
                "Re-link deleted the applied unlink/edit audit history.");
            check(!(await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c) with { Dataset = Guid.NewGuid() }, writer)).Applied &&
                !(await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c) with { Revision = Guid.NewGuid() }, writer)).Applied &&
                !(await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c with { Id = c.Id with { Sequence = 999 } }), writer)).Applied,
                "Mismatched dataset/revision/stable endpoint ID entered applied relationships.");
            var metadata = (await reader.HistoryAsync(All with { Range = new(At, At.AddDays(10)) })).Items.Single(i => i.Commit == first.Commit);
            check(!(await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, metadata), writer)).Applied &&
                !(await LedgerAnnotations.SaveAsync(reader, new(Guid.NewGuid(), snapshot.Dataset, snapshot.Revision, metadata, 0, UserClassification.Other, "bad", At), writer)).Applied,
                "User metadata became an original endpoint or accepted nested annotation.");
            await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, a), writer), check, "Self-link accepted.");
            await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c, note: new string('한', 513)), writer), check, "Oversized link note accepted.");
            await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c, note: "bad\0"), writer), check, "NUL link note accepted.");
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel(); var accepted = writer.Status.Accepted;
                await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c), writer, cancelled.Token), check, "Cancelled link was admitted.");
                check(writer.Status.Accepted == accepted, "Pre-cancelled link changed durable queue.");
            }
            // Bulk setup admissions are fixture preparation, not additional test-count padding.
            for (var i = 2; i < originals.Count; i++)
            {
                var capture = LedgerUserLinks.Capture(session, Edit(snapshot, a, originals[i], note: "bulk " + i));
                if (writer.TryEnqueue(capture) != AdmissionResult.Accepted) throw new IOException("Bulk link fixture admission failed.");
            }
            await writer.FlushAsync();
            var firstPage = await reader.LinksAsync(All, new());
            var secondPage = await reader.LinksAsync(All, new(), beforeCommit: firstPage.NextBeforeCommit, fence: firstPage.Fence, dataset: firstPage.Dataset, revision: firstPage.Revision);
            var all = firstPage.Items.AddRange(secondPage.Items);
            check(firstPage.Items.Length == 200 && secondPage.Items.Length == 51 && secondPage.NextBeforeCommit is null &&
                all.Select(x => (x.First.Commit, x.Second.Commit)).Distinct().Count() == 251,
                "Link keyset pages lost or repeated pairs.");
            var oldC = all.Single(x => x.Second.Commit == c.Commit);
            var late = await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, c, oldC.Commit, note: "late edit"), writer);
            check(late.Applied && (await reader.LinksAsync(All, new(RecordCommit: c.Commit))).Items.Single().Note == "late edit" &&
                (await reader.LinksAsync(All, new(RecordCommit: c.Commit), fence: firstPage.Fence)).Items.Single().Commit == oldC.Commit,
                "Real late edit leaked into saved link fence or fresh query did not see it.");
            check((await reader.LinksAsync(All with { ItemId = 42 }, new())).Items.Length == 200 &&
                (await reader.LinksAsync(All with { ItemId = 999 }, new())).Items.IsEmpty &&
                (await reader.LinksAsync(All with { Domain = Domain.ToString() }, new())).Items.Length == 200 &&
                (await reader.LinksAsync(All with { Confidence = Confidence.Confirmed }, new())).Items.IsEmpty &&
                (await reader.LinksAsync(All with { GapsOnly = true }, new())).Items.IsEmpty,
                "Original item/location/automatic confidence/gap filters were replaced by user interpretation.");
            var endBoundary = All with { Range = new(a.ObservedAt, b.ObservedAt) };
            check((await reader.LinksAsync(endBoundary, new(RecordCommit: b.Commit))).Items.Single().First.Commit == a.Commit &&
                (await reader.LinksAsync(All with { Range = new(At.AddDays(4), At.AddDays(6)) }, new())).Items.IsEmpty,
                "Endpoint inclusive/exclusive boundaries used metadata edit time instead of original event time.");
            check((await reader.LinksAsync(All, new(RecordCommit: b.Commit))).Items.Single().Commit == relink.Commit,
                "Per-record link query showed unrelated pairs.");
            var csvPath = Path.Combine(root, "links.csv");
            var exportProgress = new List<StatisticsExportProgress>();
            check(await LedgerDataManagement.ExportLinksCsvAsync(reader, All, firstPage, csvPath, progress: new Progress(exportProgress.Add)) == 251 &&
                exportProgress.Count == 2 && exportProgress[^1].RowsWritten == 251,
                "Link CSV exported only the displayed page.");
            var csv = Csv(csvPath);
            var formula = csv.Skip(1).Single(row => row[3] == a.Commit.ToString() && row[6] == b.Commit.ToString());
            check(csv.Count == 252 && csv.All(row => row.Length == 14) && formula[11] == "'" + command.Note && !csv.Any(row => row.Contains("late edit")) &&
                (await File.ReadAllBytesAsync(csvPath)).AsSpan(0, 3).SequenceEqual(new byte[] { 239, 187, 191 }),
                "Link CSV lost Unicode/quoted multiline cells, headers, BOM or formula protection.");
            await Throws(() => LedgerDataManagement.ExportLinksCsvAsync(reader, All, firstPage, csvPath), check, "Link CSV overwrote existing output.");
            using (var token = new CancellationTokenSource())
            {
                token.Cancel(); var destination = Path.Combine(root, "cancel.csv");
                await Throws(() => LedgerDataManagement.ExportLinksCsvAsync(reader, All, firstPage, destination, token.Token), check, "Cancelled link CSV published.");
                check(!File.Exists(destination) && !Directory.EnumerateFiles(root, "*.partial-*").Any(), "Link CSV cancellation leaked partial output.");
            }
            using (var midway = new CancellationTokenSource())
            {
                var destination = Path.Combine(root, "midway.csv");
                await Throws(() => LedgerDataManagement.ExportLinksCsvAsync(reader, All, firstPage, destination, midway.Token,
                    new Progress(_ => midway.Cancel())), check, "Mid-export link cancellation published output.");
                check(!File.Exists(destination) && !Directory.EnumerateFiles(root, "*.partial-*").Any(), "Mid-export link cancellation retained partial files.");
            }
            await Throws(() => reader.LinksAsync(All, new(), dataset: Guid.NewGuid()), check, "Foreign link query dataset accepted.");
            await Throws(() => reader.LinksAsync(All, new(), revision: Guid.NewGuid()), check, "Foreign link query revision accepted.");
            await Throws(() => reader.PrepareLinkAsync(a, metadata, snapshot.Dataset, snapshot.Revision, writer.Status.LastCommit), check, "Metadata was prepared as link endpoint.");
            var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
            var manifest = await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline);
            var backupReader = new LedgerReader(Path.Combine(backup.Directory, "ledger.db"), Character, LedgerPurpose.Offline);
            check((await backupReader.LinksAsync(All, new())).Items.Select(x => x.Commit).SequenceEqual((await reader.LinksAsync(All, new())).Items.Select(x => x.Commit)),
                "Online backup lost committed link-table/observation consistency.");
            await writer.DisposeAsync();
            check(await LedgerUserLinks.SaveAsync(reader, command) == first, "Retry through closed file created duplicate link operation.");
            long sessions;
            using (var db = SqliteRuntime.Open(path, false))
            { sessions = SqliteRuntime.Long(db, "SELECT count(*) FROM Sessions"); SqliteRuntime.Execute(db, "UPDATE Sessions SET clean=0"); }
            var removed = await LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, b, relink.Commit, active: false, note: "closed unlink"));
            using (var db = SqliteRuntime.Open(path, true))
                check(removed.Applied && SqliteRuntime.Long(db, "SELECT count(*) FROM Sessions") == sessions && SqliteRuntime.Long(db, "SELECT max(clean) FROM Sessions") == 0,
                    "Closed link edit started/recovered an inventory session or hid unclean state.");
            await Throws(() => LedgerUserLinks.SaveAsync(reader, command with { Note = "reused operation with new content" }), check,
                "Same link operation accepted changed content across sessions.");
            var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
            var restored = await LedgerDataManagement.RestoreClosedAsync(reader, preview);
            var preserved = new LedgerReader(restored.PreservedOriginal, Character, LedgerPurpose.Offline);
            check((await reader.LinksAsync(All, new(RecordCommit: b.Commit))).Items.Single().Active &&
                !(await preserved.LinksAsync(All, new(true, b.Commit))).Items.Single().Active,
                "Restore/preserved original lost pre-restore link states.");
            await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, a, b, relink.Commit)), check, "Old revision edited a restored ledger.");
            await Throws(() => LedgerDataManagement.ExportLinksCsvAsync(reader, All, firstPage, Path.Combine(root, "stale.csv")), check, "Old link snapshot exported restored source.");
            var onePair = await reader.LinksAsync(All, new(RecordCommit: b.Commit)); RestoreResult? duringExport = null;
            var changing = Path.Combine(root, "restoring.csv");
            await Throws(() => LedgerDataManagement.ExportLinksCsvAsync(reader, All, onePair, changing, progress: new Progress(_ =>
            {
                var next = LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory).GetAwaiter().GetResult();
                duringExport = LedgerDataManagement.RestoreClosedAsync(reader, next).GetAwaiter().GetResult();
            })), check, "Single-page export published after an actual source restore.");
            check(duringExport is not null && File.Exists(duringExport.PreservedOriginal) &&
                (await reader.DashboardAsync(All)).Revision != onePair.Revision && !File.Exists(changing) && !Directory.EnumerateFiles(root, "*.partial-*").Any(),
                "Restore-in-export fixture did not actually replace source or failed cleanup.");
            var current = await reader.DashboardAsync(All); var previous = relink.Commit;
            for (var i = 0; i < 23; i++) previous = (await LedgerUserLinks.SaveAsync(reader, Edit(current, a, b, previous, note: "revision " + i))).Commit;
            var bounded = await reader.PrepareLinkAsync(a, b, current.Dataset, current.Revision, long.MaxValue);
            check(bounded.History.Length == 20 && bounded.MoreHistory && bounded.Previous?.Note == "revision 22", "Pair audit loaded unbounded revisions or hid truncation.");
            await BrowserAsync(reader, a, b, check);
            var currentPair = (await reader.LinksAsync(All, new(RecordCommit: b.Commit))).Items.Single();
            var crossSession = Edit(await reader.DashboardAsync(All), a, b, currentPair.Commit, note: new string('한', 512));
            UserLinkReceipt crossReceipt;
            await using (var reopened = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
                crossReceipt = await LedgerUserLinks.SaveAsync(reader, crossSession, reopened);
            await using (var reopened = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
                check(crossReceipt.Applied && await LedgerUserLinks.SaveAsync(reader, crossSession, reopened) == crossReceipt &&
                    (await reader.LinksAsync(All, new(RecordCommit: b.Commit))).Items.Single().Note.Length == 512,
                    "New-session retry duplicated metadata or rejected full Unicode note across original sessions.");
            var absent = new LedgerReader(Path.Combine(root, "missing.db"), Character, LedgerPurpose.Offline);
            await Throws(() => LedgerUserLinks.SaveAsync(absent, Edit(current, a, b)), check, "Link edit recreated a missing original database.");
            check(!File.Exists(absent.DatabasePath), "Missing ledger was created by user link edit.");
        }
        finally { await writer.DisposeAsync(); }
    }
    private static async Task BrowserAsync(LedgerReader reader, HistoryItem a, HistoryItem b, Action<bool, string> check)
    {
        var browser = new LedgerBrowser();
        try
        {
            browser.Open(reader.DatabasePath, Character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.PrepareLink(a, b); await browser.PendingOperation;
            var draft = browser.State.LinkDraft!;
            browser.SaveLink(draft, UserLinkKind.Trade, true, "browser link"); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.LinkDraft is null && browser.State.UserLinks!.Items.Any(x => x.Note == "browser link"),
                "Actual browser link prepare/save/fresh-query path failed.");
            browser.LoadLinks(new()); await browser.PendingOperation;
            browser.NextLinks(); await browser.PendingOperation;
            check(browser.State.UserLinks?.Items.Length == 51, "Browser link page continuation failed.");
            var target = browser.State.UserLinks!.Items[0].Second.Commit;
            browser.ExpandLinkTarget(target); await browser.PendingOperation;
            check(browser.State.Detail?.Item.Commit == target, "Browser endpoint detail did not use saved link page.");
            browser.ExpandLinkTarget(long.MaxValue); await browser.PendingOperation;
            check(browser.State.Error is not null, "Browser opened a record outside its link page.");
            browser.NextLinks(first: true); await browser.PendingOperation;
            var destination = Path.Combine(Path.GetDirectoryName(reader.DatabasePath)!, "browser-links.csv");
            browser.ExportLinks(destination); await browser.PendingOperation;
            check(browser.State.Error is null && Csv(destination).Count == 252, "Browser full-condition link CSV failed.");
            browser.PrepareLink(a, b); await browser.PendingOperation;
            browser.PrepareLink(a, a); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.LinkDraft is null, "Failed replacement retained previous pair draft.");
            browser.PrepareLink(a, b); await browser.PendingOperation;
            browser.Refresh(); await browser.PendingOperation;
            check(browser.State.LinkDraft is null && browser.State.UserLinks is null, "Refresh retained stale prepared pair or link page.");
            browser.PrepareLink(a, b); await browser.PendingOperation;
            var sourceDraft = browser.State.LinkDraft!; var oldFence = (await reader.DashboardAsync(All)).Fence;
            browser.CreateOffline(Path.Combine(Path.GetDirectoryName(reader.DatabasePath)!, "other-source")); await browser.PendingOperation;
            browser.SaveLink(sourceDraft, UserLinkKind.Trade, true, "wrong source"); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.LinkDraft is null && browser.State.UserLinks is null &&
                (await reader.DashboardAsync(All)).Fence == oldFence,
                "Old prepared pair edited a switched source or original ledger.");
        }
        finally { await browser.StopAsync(); }
    }
    private static async Task BenchmarkAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        // 10k pairs sharing one endpoint is deliberately unfriendly to detail/list cardinality.
        for (var i = 1; i <= 10001; i++)
        {
            if (writer.TryEnqueue(Original(session, i)) != AdmissionResult.Accepted) throw new IOException("Link benchmark original admission failed.");
            if (i % 100 == 0) await writer.FlushAsync();
        }
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var view = await reader.DashboardAsync(All);
        var first = (await reader.DetailAsync(1)).Item;
        for (var i = 2; i <= 10001; i++)
        {
            // Read fixtures by stable stored ID, not fictitious game data or real character DB.
            var second = new HistoryItem(i, new(session.Id, "user-link-test", i), At.AddSeconds(i), "Observation", "synthetic original", Confidence.Unclassified, 1, 0, false);
            var capture = LedgerUserLinks.Capture(session, Edit(view, first, second));
            if (writer.TryEnqueue(capture) != AdmissionResult.Accepted) throw new IOException("Link benchmark metadata admission failed.");
            if (i % 100 == 0) await writer.FlushAsync();
        }
        await writer.FlushAsync();
        var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
        var page = await reader.LinksAsync(All, new(RecordCommit: 1)); var firstMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart(); var next = await reader.LinksAsync(All, page.Query, beforeCommit: page.NextBeforeCommit, fence: page.Fence); var nextMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart(); var missing = await reader.LinksAsync(All with { ItemId = 999 }, new()); var missingMs = timer.Elapsed.TotalMilliseconds;
        var memoryDelta = GC.GetTotalMemory(true) - memory;
        check(page.Items.Length == 200 && next.Items.Length == 200 && page.Items.Select(x => x.Commit).Intersect(next.Items.Select(x => x.Commit)).Count() == 0 && missing.Items.IsEmpty,
            "10k-link benchmark lost bounded page semantics or fabricated absent filter matches.");
        await File.WriteAllTextAsync(Path.Combine(root, "user-link-benchmark.json"), JsonSerializer.Serialize(new
        {
            Observations = writer.Status.LastCommit, Pairs = 10000, First200Ms = firstMs, Next200Ms = nextMs, MissingItemMs = missingMs,
            ManagedMemoryDeltaBytes = memoryDelta, WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
            PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64, Runtime = Environment.Version.ToString(),
            OS = Environment.OSVersion.ToString(), Processors = Environment.ProcessorCount,
            Scope = "Synthetic Offline links only; not game performance"
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task AtomicityAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var path = Path.Combine(root, "ledger.db");
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        { writer.TryEnqueue(Original(session, 1)); writer.TryEnqueue(Original(session, 2)); await writer.FlushAsync(); }
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var snapshot = await reader.DashboardAsync(All);
        var rows = (await reader.HistoryAsync(All)).Items; var capture = LedgerUserLinks.Capture(session, Edit(snapshot, rows[0], rows[1]));
        using var db = SqliteRuntime.Open(path, false); var rollback = false;
        try { LedgerWriter.Write(db, session, [new(capture, 0, capture.EstimatedBytes)], [], new() { AfterObservation = _ => throw new IOException("link rollback test") }); }
        catch (IOException) { rollback = true; }
        check(rollback && LedgerWriter.MaximumCommit(db) == snapshot.Fence &&
            SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name IN('UserLinks','ix_user_link_operation','ix_user_link_pair','ix_user_link_second')") == 0,
            "Link transaction left partial observation, link or index after failure.");
    }
    private static async Task QueueAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var path = Path.Combine(root, "ledger.db");
        var hold = false; using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new LedgerWriteHooks { BeforeTransaction = () => { if (!Volatile.Read(ref hold)) return; entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("offline link queue gate"); } };
        var writer = await LedgerWorkspace.OpenForChecksAsync(path, session, LedgerPurpose.Offline, new(QueueCapacity: 1, BatchSize: 1), hooks);
        try
        {
            writer.TryEnqueue(Original(session, 1)); await writer.FlushAsync(); writer.TryEnqueue(Original(session, 2)); await writer.FlushAsync();
            var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var snapshot = await reader.DashboardAsync(All); var rows = (await reader.HistoryAsync(All)).Items;
            using var token = new CancellationTokenSource(); Volatile.Write(ref hold, true);
            var accepted = LedgerUserLinks.SaveAsync(reader, Edit(snapshot, rows[0], rows[1]), writer, token.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); token.Cancel();
            await Throws(() => LedgerUserLinks.SaveAsync(reader, Edit(snapshot, rows[0], rows[1]), writer), check, "Full user link queue accepted unbounded work.");
            check(writer.Status.Rejected == 1 && writer.Status.GapCount == 0, "Rejected link metadata invalidated quantity coverage.");
            release.Set(); var receipt = await accepted;
            check(receipt.Applied && (await reader.LinksAsync(All, new())).Items.Length == 1, "Admitted link was discarded when its UI token cancelled.");
        }
        finally { release.Set(); await writer.DisposeAsync(); }
    }
}
