using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ReviewScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 77);
    private static readonly LedgerDomain Domain = new("character", 77, 0);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
    private static CaptureEnvelope Baseline(LedgerSession session, long seq, long epoch, long amount, bool verified = true) =>
        new(Character, new(session.Id, "review", seq), DateTimeOffset.UtcNow.AddMinutes(-1), seq, "review/v1", "regression",
            [new(Domain, epoch, true, verified, [new(Gil, "Gil", true, null, amount)])], []);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var failures = new List<string>();
        foreach (var (name, run) in new (string, Func<string, Action<bool, string>, Task>)[]
        {
            ("quantity-watermarks", WatermarksAsync), ("gap-only-flush", GapFlushAsync),
            ("gap-only-failed-shutdown", GapFailureAsync), ("clock-rollback", ClockAsync),
            ("restore-branches-and-stale-details", RestoreBranchesAsync), ("changed-backup-after-preview", ChangedBackupAsync),
            ("readers-block-restore", ReaderContentionAsync), ("special-paths-and-backup-cancel", PathsAndCancellationAsync),
            ("integer-overflow", OverflowAsync), ("missing-restore-target", MissingRestoreAsync),
        })
        {
            try { await run(Path.Combine(root, "review-" + name), check); }
            catch (Exception e) { failures.Add(name + ": " + e.Message); }
        }
        if (failures.Count > 0) throw new InvalidOperationException("Review regressions:\n" + string.Join('\n', failures));
        Console.WriteLine("Additional boundary review regressions passed.");
    }

    private static async Task WatermarksAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        writer.TryEnqueue(Baseline(writer.Session, 10, 1, 100));
        writer.TryEnqueue(Baseline(writer.Session, 20, 2, 999, false));
        writer.TryEnqueue(Baseline(writer.Session, 30, 1, 1));
        await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 100, "Old epoch baseline cleared a newer unverified epoch.");
        writer.TryEnqueue(Baseline(writer.Session, 40, 2, 200));
        writer.TryEnqueue(Baseline(writer.Session, 60, 2, 999, false));
        writer.TryEnqueue(Baseline(writer.Session, 50, 2, 300));
        await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 200, "Late baseline ignored the unverified sequence watermark.");
        writer.TryEnqueue(Baseline(writer.Session, 70, 2, 250));
        writer.TryEnqueue(Baseline(writer.Session, 65, 3, 400));
        await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 250, "Higher epoch reset same-source sequence ordering.");
        writer.TryEnqueue(Baseline(writer.Session, 80, 3, 350));
        writer.TryEnqueue(Baseline(writer.Session, 100, 3, 450) with { Id = new(writer.Session.Id, "other-source", 100) });
        await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 350, "Competing source replaced a baseline without a new epoch.");
        writer.TryEnqueue(Baseline(writer.Session, 101, 4, 500) with { Id = new(writer.Session.Id, "other-source", 101) });
        await writer.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 500, "Fresh complete baseline failed after rejected stale evidence.");
    }

    private static async Task GapFlushAsync(string root, Action<bool, string> check)
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var writer = await LedgerWorkspace.OpenForChecksAsync(Path.Combine(root, "ledger.db"), new(Guid.NewGuid(), Character), LedgerPurpose.Offline,
            new(QueueBytes: 4096), new() { BeforeTransaction = () => { entered.Set(); if (!release.Wait(5000)) throw new TimeoutException(); } });
        try
        {
            var large = new CaptureEnvelope(Character, new(writer.Session.Id, "oversized", 1), DateTimeOffset.UtcNow, 1, "test", new string('x', 4096), [], []);
            writer.TryEnqueue(large);
            check(entered.Wait(5000), "Gap transaction did not start.");
            var flush = writer.FlushAsync();
            check(!flush.IsCompleted, "Flush reported success while a queue-independent Gap was uncommitted.");
            var cancellations = Enumerable.Range(0, 16).Select(async _ =>
            {
                using var cancellation = new CancellationTokenSource();
                var waiting = writer.FlushAsync(cancellation.Token); cancellation.Cancel();
                try { await waiting; return false; } catch (OperationCanceledException) { return true; }
            });
            check((await Task.WhenAll(cancellations)).All(cancelled => cancelled), "Concurrent cancelled flush requests reported success.");
            release.Set(); await flush;
            check((await new LedgerReader(writer.DatabasePath, Character, LedgerPurpose.Offline).HistoryAsync(All)).Items.Single().Kind == "Gap", "Flushed Gap was not durable.");
        }
        finally { release.Set(); await writer.DisposeAsync(); }
    }

    private static async Task GapFailureAsync(string root, Action<bool, string> check)
    {
        var writer = await LedgerWorkspace.OpenForChecksAsync(Path.Combine(root, "ledger.db"), new(Guid.NewGuid(), Character), LedgerPurpose.Offline,
            new(QueueBytes: 4096, ShutdownMilliseconds: 100), new() { BeforeTransaction = () => throw new IOException("injected Gap save failure") });
        writer.TryEnqueue(new(Character, new(writer.Session.Id, "oversized", 1), DateTimeOffset.UtcNow, 1, "test", new string('x', 4096), [], []));
        await WaitAsync(() => writer.Status.Error is not null);
        try
        {
            using var cancel = new CancellationTokenSource(100);
            var cancelled = false;
            try { await writer.FlushAsync(cancel.Token); } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "Failed Gap-only write reported a successful flush.");
        }
        finally { await writer.DisposeAsync(); }
        var failed = false;
        try { await writer.FlushAsync(); } catch (IOException) { failed = true; }
        check(failed && !writer.Status.CleanShutdown, "Stopped writer hid an unsaved Gap because record pending was zero.");
    }

    private static async Task ClockAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using (var first = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { first.TryEnqueue(Baseline(first.Session, 1, 1, 10)); await first.FlushAsync(); }
        using (var db = SqliteRuntime.Open(path, false))
            SqliteRuntime.Execute(db, "UPDATE Sessions SET clean=0,started=$future", ("$future", DateTimeOffset.UtcNow.AddYears(10).UtcTicks));
        await using (var second = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
            check(second.Status.GapCount == 1, "Unclean prior session not detected.");
        await using (var third = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        {
            check(third.Status.GapCount == 0, "Clock rollback kept treating a historical crash as the latest session.");
            check(third.Status.LastSavedAt is not null, "Reopened storage forgot its last committed timestamp.");
        }
        check((await new LedgerReader(path, Character, LedgerPurpose.Offline).DashboardAsync(All)).CleanShutdown, "Dashboard chose the latest session by wall clock instead of insertion order.");
    }

    private static async Task RestoreBranchesAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(writer.Session, 1, 1, 10)); await writer.FlushAsync(); }
        var initial = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "initial"));
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(writer.Session, 1, 1, 20)); await writer.FlushAsync(); }
        var branchA = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "branch-a"));
        var oldPage = await reader.HistoryAsync(All);
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, initial.Directory);
        await LedgerDataManagement.RestoreClosedAsync(reader, preview);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(writer.Session, 1, 1, 30)); await writer.FlushAsync(); }
        var branchPreview = await LedgerDataManagement.PreviewRestoreAsync(reader, branchA.Directory);
        check(branchPreview.RemovedObservations == 1 && branchPreview.CurrentCommit == branchPreview.BackupCommit,
            "Restore preview hid a divergent record that reused a pre-restore commit number.");
        browser.Expand(oldPage.Items[0].Commit); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.Detail is null, "Old history row opened a different post-restore record under a reused commit ID.");
        await browser.StopAsync();
    }

    private static async Task ChangedBackupAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(writer.Session, 1, 1, 10)); await writer.FlushAsync(); }
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        var backupPath = Path.Combine(backup.Directory, "ledger.db");
        using (var db = SqliteRuntime.Open(backupPath, false)) SqliteRuntime.Execute(db, "UPDATE Holdings SET quantity=999");
        using (var stream = File.OpenRead(backupPath))
        {
            var changed = backup.Manifest with { Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) };
            await File.WriteAllTextAsync(Path.Combine(backup.Directory, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(changed));
        }
        var rejected = false;
        try { await LedgerDataManagement.RestoreClosedAsync(reader, preview); } catch (InvalidDataException) { rejected = true; }
        check(rejected && (await reader.DashboardAsync(All)).Holdings.Single().Quantity == 10, "Backup content changed after preview but replacement still ran.");
    }

    private static async Task ReaderContentionAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
        writer.TryEnqueue(Baseline(writer.Session, 1, 1, 10)); await writer.FlushAsync();
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        RestorePreview preview;
        using (var oldReader = SqliteRuntime.Open(path, true))
        using (var snapshot = new SqliteUnitOfWork(oldReader, true))
        {
            _ = SqliteRuntime.Long(oldReader, "SELECT count(*) FROM Observations");
            writer.TryEnqueue(Baseline(writer.Session, 2, 1, 20)); await writer.FlushAsync();
            await writer.DisposeAsync();
            preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
            var blocked = false;
            try { await LedgerDataManagement.RestoreClosedAsync(reader, preview); }
            catch (Exception e) when (e is IOException or Microsoft.Data.Sqlite.SqliteException) { blocked = true; }
            check(blocked && (await reader.DashboardAsync(All)).Holdings.Single().Quantity == 20, "Restore changed the DB while a reader held older WAL pages.");
        }
        var restored = await LedgerDataManagement.RestoreClosedAsync(reader, preview);
        check(File.Exists(restored.PreservedOriginal) && (await reader.DashboardAsync(All)).Holdings.Single().Quantity == 10,
            "Restore did not recover after the WAL reader closed.");
    }

    private static async Task PathsAndCancellationAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "한글 # % +", "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(writer.Session, 1, 1, 10)); await writer.FlushAsync(); }
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "백업 # % +"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        check(preview.RemovedObservations == 0 && preview.BackupSha256 == backup.Manifest.Sha256,
            "Read-only attached preview mishandled Unicode, spaces, hash or percent in paths.");
        check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline)).Sha256 == backup.Manifest.Sha256,
            "Read-only preview changed its backup source.");
        using var cancel = new CancellationTokenSource();
        var reports = 0;
        var destination = Path.Combine(root, "cancelled-backup");
        var cancelled = false;
        try
        {
            await LedgerDataManagement.BackupAsync(reader, destination, new InlineProgress(_ => { reports++; cancel.Cancel(); }), cancellationToken: cancel.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        check(reports > 0 && cancelled && !Directory.Exists(destination) && Directory.GetDirectories(root, "cancelled-backup.partial-*").Length == 0,
            "Cancellation after a real backup step published or retained a partial backup.");
    }

    private static async Task OverflowAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        await using var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
        foreach (var seq in new[] { 1L, 2L })
            writer.TryEnqueue(new(Character, new(writer.Session.Id, "overflow", seq), DateTimeOffset.UtcNow.AddMinutes(-1), seq, "test", "large quantity", [],
                [new(Domain, Gil, "Gil", true, FlowKind.Acquisition, seq == 1 ? long.MaxValue : 1, Confidence.Confirmed, true, "proof")]));
        await writer.FlushAsync();
        var rejected = false;
        try { await reader.DashboardAsync(All); }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.Message.Contains("overflow", StringComparison.OrdinalIgnoreCase)) { rejected = true; }
        check(rejected && (await reader.HistoryAsync(All)).Items.Length == 2, "Aggregate overflow wrapped/clipped the total or damaged originals.");
    }

    private static async Task MissingRestoreAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        { writer.TryEnqueue(Baseline(writer.Session, 1, 1, 10)); await writer.FlushAsync(); }
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        File.Move(path, path + ".missing-test");
        var refused = false;
        try { await LedgerDataManagement.RestoreClosedAsync(reader, preview); } catch (Microsoft.Data.Sqlite.SqliteException) { refused = true; }
        check(refused && !File.Exists(path) && File.Exists(path + ".missing-test"), "Failed restore created an empty replacement for a missing original.");
    }

    private sealed class InlineProgress(Action<BackupProgress> report) : IProgress<BackupProgress>
    { public void Report(BackupProgress value) => report(value); }

    private static async Task WaitAsync(Func<bool> predicate)
    { var timer = System.Diagnostics.Stopwatch.StartNew(); while (!predicate()) { if (timer.ElapsedMilliseconds > 5000) throw new TimeoutException(); await Task.Delay(10); } }
}
