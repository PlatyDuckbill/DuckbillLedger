using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class StorageScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, ulong.MaxValue);
    private static readonly LedgerDomain Body = new("character", ulong.MaxValue, 0);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryFilter All = new(new HistoryRange(DateTimeOffset.UnixEpoch, new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero)));
    private static CaptureEnvelope Capture(LedgerSession session, long sequence, long? before, long after, bool baseline = false, long epoch = 1,
        FlowKind? kind = null, long quantity = 0, bool verified = true, Confidence confidence = Confidence.Confirmed,
        DateTimeOffset? at = null, string evidence = "test evidence") =>
        new(session.Character, new(session.Id, "test", sequence), at ?? At, sequence, "offline-check/v1", evidence,
            [new(Body, epoch, baseline, verified, [new(Gil, "Gil", true, before, after)])],
            kind is null ? [] : [new(Body, Gil, "Gil", true, kind.Value, quantity, confidence, verified, evidence)]);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        Console.WriteLine("Checking durable quantities, retries, filters and backup...");
        var path = Path.Combine(root, "main", "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var workspace = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        check(System.Version.Parse(SqliteRuntime.Version) >= new Version(3, 51, 3), "Unsafe SQLite runtime.");
        check(workspace.TryEnqueue(Capture(session with { Id = Guid.NewGuid() }, 1, null, 1, true)) == AdmissionResult.WrongSession, "Old session admitted.");
        check(workspace.TryEnqueue(Capture(session with { Character = new(GameRegion.Korea, 1) }, 1, null, 1, true)) == AdmissionResult.WrongSession, "Other character admitted.");
        var baseline = Capture(session, 1, null, 1000, true);
        check(workspace.TryEnqueue(baseline) == AdmissionResult.Accepted, "Baseline rejected.");
        check(workspace.TryEnqueue(Capture(session, 2, 1000, 1100, kind: FlowKind.Acquisition, quantity: 100)) == AdmissionResult.Accepted, "Change rejected.");
        workspace.TryEnqueue(Capture(session, 3, 1100, 1000, kind: FlowKind.Transfer, quantity: 100));
        workspace.TryEnqueue(Capture(session, 4, 0, 460_000_000, epoch: 2, kind: FlowKind.Acquisition, quantity: 460_000_000, verified: false));
        await workspace.FlushAsync();
        var initial = await reader.DashboardAsync(All);
        check(initial.Holdings.Single().Quantity == 1000 && initial.Holdings.Single().Coverage == DomainCoverage.Unverified, "Unverified retainer-like change applied.");
        check(initial.Totals.Single().Acquired == 100 && initial.Totals.Single().Expended == 0, "Transfer or unverified amount entered income.");
        check(initial.UnconfirmedFlows == 1 && initial.UnverifiedUpdates == 1, "Unverified records hidden.");
        check(workspace.Status.Completed == 4 && workspace.Status.Pending == 0 && workspace.Status.LastSavedAt is not null, "Saved status preceded commit.");
        workspace.TryEnqueue(baseline);
        await workspace.FlushAsync();
        check((await reader.HistoryAsync(All)).Items.Length == 4 && (await reader.DashboardAsync(All)).Totals.Single().Acquired == 100, "Retry applied twice.");
        var detail = await reader.DetailAsync(initial.Recent.Last().Commit);
        check(detail.Original?.Character.ContentId == ulong.MaxValue && detail.Original.Updates.Single().Values.Single().Asset == Gil, "Unsigned identity or asset lost on JSON roundtrip.");
        workspace.TryEnqueue(Capture(session, 6, null, 0, true, epoch: 3));
        workspace.TryEnqueue(Capture(session, 5, 0, 999, epoch: 3, kind: FlowKind.Acquisition, quantity: 999));
        await workspace.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 0, "Out-of-order result replaced latest known zero.");
        workspace.TryEnqueue(Capture(session, 7, null, 10, true, epoch: 4, at: At.AddMonths(-6)));
        await workspace.FlushAsync();
        var recentFilter = new HistoryFilter(new HistoryRange(At.AddDays(-1), At.AddDays(1)));
        check((await reader.DashboardAsync(recentFilter)).Holdings.Single().Quantity == 10, "Current holdings incorrectly depended on period.");
        check((await reader.HistoryAsync(recentFilter with { ItemId = 9999 })).Items.IsEmpty, "Item filter ignored.");
        check((await reader.HistoryAsync(recentFilter with { Domain = Body.ToString() })).Items.Length == 6, "Domain filter failed.");
        check((await reader.HistoryAsync(recentFilter with { GapsOnly = true })).Items.Length == 2, "Gap filter failed.");
        check((await reader.HistoryAsync(new(new HistoryRange(At, At.AddTicks(1))))).Items.Length == 6 &&
            (await reader.HistoryAsync(new(new HistoryRange(At.AddTicks(-1), At)))).Items.IsEmpty, "UTC half-open boundary failed.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline)).LastCommit == workspace.Status.LastCommit, "Backup fence mismatch.");
        workspace.TryEnqueue(Capture(session, 8, 10, 20, epoch: 4, kind: FlowKind.Acquisition, quantity: 10));
        await workspace.FlushAsync();
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        check(preview.RemovedObservations == 1 && preview.CurrentCommit > preview.BackupCommit, "Restore preview did not describe lost records.");
        await ThrowsAsync(() => LedgerDataManagement.RestoreClosedAsync(reader, preview), check, "Restore while writer active succeeded.");
        await workspace.DisposeAsync();
        check(workspace.Status.CleanShutdown && workspace.TryEnqueue(baseline) == AdmissionResult.Closed, "Normal shutdown did not drain/close admission.");
        await ThrowsAsync(() => LedgerDataManagement.RestoreForChecksAsync(reader, preview, () => throw new IOException("injected reopen failure")), check, "Restore failure injection did not fail.");
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 20, "Failed restore did not roll back original.");
        var restored = await LedgerDataManagement.RestoreClosedAsync(reader, preview);
        check(File.Exists(restored.PreservedOriginal) && (await reader.DashboardAsync(All)).Holdings.Single().Quantity == 10, "Restore did not preserve original or restore balance.");
        await ThrowsAsync(() => reader.HistoryAsync(All, fence: initial.Fence, dataset: initial.Dataset, revision: initial.Revision), check,
            "Pre-restore query revision was accepted after replacement.");
        await ThrowsAsync(() => LedgerDataManagement.ValidateBackupAsync(backup.Directory, new(GameRegion.Korea, 1), LedgerPurpose.Offline), check, "Different-character backup accepted.");
        await ThrowsAsync(() => LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Character), check, "Offline backup accepted as real data.");
        var manifestFile = Path.Combine(backup.Directory, "manifest.json");
        var manifestText = await File.ReadAllTextAsync(manifestFile);
        await File.WriteAllTextAsync(manifestFile, manifestText.Replace(backup.Manifest.Sha256, new string('0', 64), StringComparison.Ordinal));
        await ThrowsAsync(() => LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline), check, "Corrupt backup hash accepted.");
        await File.WriteAllTextAsync(manifestFile, manifestText);
        await using (var reopened = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline))
        {
            check((await reader.DashboardAsync(All)).Coverage.Single().Coverage == DomainCoverage.Gap, "New session inherited quantity continuity.");
        }
        await ThrowsAsync(async () => { await using var _ = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), new(GameRegion.Korea, 1)), LedgerPurpose.Offline); }, check, "Character DB contamination allowed.");
        await QueueAndFailuresAsync(root, check);
        await PaginationAndCsvAsync(root, check);
        await CrashRecoveryAsync(root, check);
        await BackupDuringWritesAsync(root, check);
        await AdditionalScenarios.RunAsync(root, check);
        await ReviewScenarios.RunAsync(root, check);
        await BrowserPeriodScenarios.RunAsync(root, check);
        Console.WriteLine("Storage scenarios passed.");
    }

    private static async Task ThrowsAsync(Func<Task> action, Action<bool, string> check, string message)
    {
        var failed = false;
        try { await action(); } catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or NotSupportedException or Microsoft.Data.Sqlite.SqliteException) { failed = true; }
        check(failed, message);
    }

    private static async Task QueueAndFailuresAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "queue", "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hooks = new LedgerWriteHooks { BeforeTransaction = () => { entered.Set(); if (!release.Wait(5000)) throw new TimeoutException(); } };
        await using var workspace = await LedgerWorkspace.OpenForChecksAsync(path, session, LedgerPurpose.Offline, new(2, BatchSize: 1), hooks);
        workspace.TryEnqueue(Capture(session, 1, null, 10, true));
        check(entered.Wait(5000), "Queue gate did not start.");
        check(workspace.TryEnqueue(Capture(session, 2, 10, 11)) == AdmissionResult.Accepted &&
            workspace.TryEnqueue(Capture(session, 3, 11, 12)) == AdmissionResult.QueueFull, "Queue bound ignored in-flight batch.");
        check(workspace.Status.Pending == 2 && workspace.Status.GapCount > 0, "Overflow gap not independent of full queue.");
        release.Set();
        await workspace.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var overflowSnapshot = await reader.DashboardAsync(All);
        check(overflowSnapshot.Holdings.All(h => h.Quantity <= 10) && overflowSnapshot.Coverage.Single().Coverage == DomainCoverage.Gap,
            "Pre-loss queued baseline cleared a later overflow.");
        workspace.TryEnqueue(Capture(session, 4, null, 12, true, 2));
        await workspace.FlushAsync();
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 12 &&
            (await reader.DashboardAsync(All)).Coverage.Single().Coverage == DomainCoverage.LastKnown, "New baseline did not recover gap.");
        var failPath = Path.Combine(root, "failure", "ledger.db");
        var failSession = new LedgerSession(Guid.NewGuid(), Character);
        var failing = 1;
        var failHooks = new LedgerWriteHooks { AfterObservation = _ => { if (Volatile.Read(ref failing) == 1) throw new IOException("injected disk failure after observation"); } };
        await using var failingWorkspace = await LedgerWorkspace.OpenForChecksAsync(failPath, failSession, LedgerPurpose.Offline, new(BatchSize: 1), failHooks);
        failingWorkspace.TryEnqueue(Capture(failSession, 1, null, 42, true));
        await WaitUntilAsync(() => failingWorkspace.Status.Error is not null);
        var failReader = new LedgerReader(failPath, Character, LedgerPurpose.Offline);
        check((await failReader.HistoryAsync(All)).Items.IsEmpty && (await failReader.DashboardAsync(All)).Holdings.IsEmpty, "Failed transaction left partial data.");
        check(failingWorkspace.Status.Pending == 1 && failingWorkspace.Status.LastSavedAt is null, "Failed write reported saved.");
        Volatile.Write(ref failing, 0);
        await failingWorkspace.FlushAsync();
        check((await failReader.HistoryAsync(All)).Items.Length == 1 && (await failReader.DashboardAsync(All)).Holdings.Single().Quantity == 42, "Retry lost or duplicated transaction.");
        using (var locked = SqliteRuntime.Open(failPath, false))
        using (var transaction = new SqliteUnitOfWork(locked))
        {
            failingWorkspace.TryEnqueue(Capture(failSession, 2, 42, 43));
            await WaitUntilAsync(() => failingWorkspace.Status.Error is not null);
            check(failingWorkspace.Status.Pending == 1, "Actual SQLite lock lost pending record.");
        }
        await failingWorkspace.FlushAsync();
        check((await failReader.DashboardAsync(All)).Holdings.Single().Quantity == 43, "Actual lock recovery failed.");
        var stopped = await LedgerWorkspace.OpenForChecksAsync(Path.Combine(root, "stopped", "ledger.db"), new(Guid.NewGuid(), Character), LedgerPurpose.Offline,
            new(BatchSize: 1, ShutdownMilliseconds: 150), new() { BeforeTransaction = () => throw new IOException("permanent failure") });
        stopped.TryEnqueue(Capture(stopped.Session, 1, null, 1, true));
        await stopped.DisposeAsync();
        check(stopped.Status.Pending == 1 && !stopped.Status.CleanShutdown && !stopped.Status.Accepting, "Unflushed shutdown marked clean.");
        await ThrowsAsync(() => stopped.FlushAsync(), check, "Flush succeeded after unsaved shutdown.");
    }

    private static async Task PaginationAndCsvAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "pages", "ledger.db");
        await using var workspace = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
        for (var i = 1; i <= 301; i++) workspace.TryEnqueue(new(Character, new(workspace.Session.Id, "same-time", i), At, i, "test/v1", "same instant", [],
            [new(Body, Gil, i == 1 ? " \t=FORMULA(1)\"\n" : "Gil", true, FlowKind.Acquisition, 1, Confidence.Confirmed, true, "receipt")]));
        await workspace.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var first = await reader.HistoryAsync(All);
        workspace.TryEnqueue(new(Character, new(workspace.Session.Id, "same-time", 302), At, 302, "test/v1", "late insert", [], []));
        await workspace.FlushAsync();
        var second = await reader.HistoryAsync(All, cursor: first.Next, fence: first.Fence, dataset: first.Dataset);
        var ids = first.Items.Concat(second.Items).Select(i => i.Commit).ToArray();
        check(ids.Length == 301 && ids.Distinct().Count() == 301 && second.Next is null, "Fixed-fence keyset pagination lost/duplicated same-time rows.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var cancelledProperly = false;
        try { await reader.DashboardAsync(All, cancelled.Token); } catch (OperationCanceledException) { cancelledProperly = true; }
        check(cancelledProperly, "Read cancellation ignored.");
        await ThrowsAsync(() => reader.HistoryAsync(All, dataset: Guid.NewGuid()), check, "Stale dataset result accepted.");
        var csvPath = Path.Combine(root, "export.csv");
        var rows = await LedgerDataManagement.ExportCsvAsync(reader, All with { ItemId = 1 }, csvPath);
        var csv = await File.ReadAllTextAsync(csvPath);
        check(rows == 301 && csv.Contains("\"' \t=FORMULA(1)\"\"\n\"", StringComparison.Ordinal), "CSV filter, quotes, multiline or formula prevention failed.");
        await ThrowsAsync(() => LedgerDataManagement.ExportCsvAsync(reader, All, csvPath), check, "Existing CSV overwritten.");
        var cancelledBackup = false;
        try { await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "cancelled-backup"), cancellationToken: cancelled.Token); } catch (OperationCanceledException) { cancelledBackup = true; }
        check(cancelledBackup && !Directory.Exists(Path.Combine(root, "cancelled-backup")), "Cancelled backup published.");
        using (var db = SqliteRuntime.Open(path, true))
        {
            using var cmd = SqliteRuntime.Command(db, "EXPLAIN QUERY PLAN SELECT commit_id FROM Observations WHERE observed >= $f AND observed < $t AND commit_id <= $c ORDER BY observed DESC,commit_id DESC LIMIT 200",
                ("$f", At.AddDays(-1).UtcTicks), ("$t", At.AddDays(1).UtcTicks), ("$c", long.MaxValue));
            using var plan = cmd.ExecuteReader();
            var text = ""; while (plan.Read()) text += plan.GetString(3);
            check(text.Contains("ix_observed", StringComparison.Ordinal) && !text.Contains("TEMP B-TREE", StringComparison.Ordinal), "History page missed range/order index.");
        }
    }

    public static async Task CrashChildAsync(string path, string phase, string signal)
    {
        LedgerWriteHooks? hooks = phase == "before" ? new() { AfterObservation = _ => { File.WriteAllText(signal, "uncommitted"); Thread.Sleep(Timeout.Infinite); } } : null;
        await using var workspace = await LedgerWorkspace.OpenForChecksAsync(Path.GetFullPath(path), new(Guid.NewGuid(), Character), LedgerPurpose.Offline, new(BatchSize: 1), hooks);
        workspace.TryEnqueue(Capture(workspace.Session, 1, null, 123, true));
        await workspace.FlushAsync();
        File.WriteAllText(signal, "committed");
        await Task.Delay(Timeout.Infinite);
    }

    private static async Task CrashRecoveryAsync(string root, Action<bool, string> check)
    {
        foreach (var phase in new[] { "before", "after" })
        {
            var path = Path.Combine(root, "crash-" + phase, "ledger.db");
            var signal = Path.Combine(root, "crash-" + phase + ".signal");
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            foreach (var arg in new[] { "--crash-child", path, phase, signal }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            try { await WaitUntilAsync(() => File.Exists(signal), 15_000); }
            finally { if (!process.HasExited) process.Kill(true); await process.WaitForExitAsync(); }
            await using var workspace = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
            var snapshot = await new LedgerReader(path, Character, LedgerPurpose.Offline).DashboardAsync(All);
            check(snapshot.Holdings.Length == (phase == "before" ? 0 : 1) && (phase == "before" || snapshot.Holdings[0].Quantity == 123), "Forced process death violated commit atomicity/durability.");
            check(snapshot.Recent.Any(i => i.Kind == "Gap") && workspace.Status.GapCount > 0, "Crash restart did not expose unobserved interval.");
        }
    }

    private static async Task BackupDuringWritesAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "concurrent", "ledger.db");
        await using var workspace = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline, new(BatchSize: 16, CommitMilliseconds: 10));
        workspace.TryEnqueue(Capture(workspace.Session, 1, null, 0, true));
        await workspace.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var backupTask = LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "concurrent-backup"));
        for (var i = 2; i <= 501; i++) workspace.TryEnqueue(Capture(workspace.Session, i, i - 2, i - 1));
        await workspace.FlushAsync();
        var backup = await backupTask;
        var snapshot = await new LedgerReader(Path.Combine(backup.Directory, "ledger.db"), Character, LedgerPurpose.Offline).DashboardAsync(All);
        check(snapshot.Holdings.Single().Quantity == backup.Manifest.LastCommit - 1 && backup.Manifest.Observations == backup.Manifest.LastCommit, "Concurrent backup cut across atomic balance/observation commit.");
        check((await reader.DashboardAsync(All)).Holdings.Single().Quantity == 500 && workspace.Status.Pending == 0, "Backup disrupted writes.");
        await ThrowsAsync(async () => { await using var _ = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline); }, check, "Second writer allowed.");
    }

    public static async Task<object> BenchmarkAsync(string root, int count, Action<bool, string> check)
    {
        Console.WriteLine($"Benchmarking {count:N0} synthetic observations...");
        var path = Path.Combine(root, "benchmark", "ledger.db");
        var timer = Stopwatch.StartNew();
        var memoryBefore = GC.GetTotalMemory(true);
        var maximumPendingBytes = 0L;
        await using var workspace = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), Character), LedgerPurpose.Offline);
        for (var i = 1; i <= count; i++)
        {
            var envelope = new CaptureEnvelope(Character, new(workspace.Session.Id, "benchmark", i), At.AddMinutes(-(i % 3_000_000)), i, "synthetic/v1", "benchmark", [],
                [new(Body, Gil, "Gil", true, FlowKind.Acquisition, 1, Confidence.Confirmed, true, "synthetic receipt")]);
            if (workspace.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Benchmark overflowed queue.");
            maximumPendingBytes = Math.Max(maximumPendingBytes, workspace.Status.PendingBytes);
            if (i % 2000 == 0) await workspace.FlushAsync();
        }
        await workspace.FlushAsync();
        var writeMs = timer.Elapsed.TotalMilliseconds;
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        timer.Restart(); var page = await reader.HistoryAsync(All); var pageMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart(); var snapshot = await reader.DashboardAsync(All); var aggregateMs = timer.Elapsed.TotalMilliseconds;
        check(snapshot.Totals.Single().Acquired == count && page.Items.Length == Math.Min(200, count) && workspace.Status.Rejected == 0, "Benchmark result or bounded admission failed.");
        timer.Restart(); var activities = await reader.ActivitiesAsync(All); var activityMs = timer.Elapsed.TotalMilliseconds;
        check(activities.Items.Length == Math.Min(200, count), "Representative grouped page lost unlinked legacy records.");
        var statisticsFilter = All with { Range = new(At.AddMinutes(-count - 1), At.AddTicks(1)) };
        var statisticsMemory = GC.GetTotalMemory(true);
        timer.Restart(); var statistics = await reader.StatisticsAsync(statisticsFilter, StatisticsPeriod.Month, TimeZoneInfo.Utc); var statisticsMs = timer.Elapsed.TotalMilliseconds;
        var statisticsMemoryDelta = GC.GetTotalMemory(true) - statisticsMemory;
        check(statistics.Rows.Sum(r => r.Confirmed.Acquired) == count && statistics.Next is null,
            "Representative time-bucket statistics lost rows or financial parity.");
        var trendMemory = GC.GetTotalMemory(true);
        timer.Restart(); var trend = await reader.FlowTrendAsync(statisticsFilter, Gil, true, FlowCause.Unspecified,
            StatisticsPeriod.Month, TimeZoneInfo.Utc, fence: statistics.Fence, dataset: statistics.Dataset, revision: statistics.Revision);
        var trendMs = timer.Elapsed.TotalMilliseconds; var trendMemoryDelta = GC.GetTotalMemory(true) - trendMemory;
        check(trend.Points.Length <= LedgerReader.StatisticsWindowPeriods && trend.Points.Sum(p => p.Values.Confirmed.Acquired) == count &&
            trend.Points.All(p => p.Values.Estimated.Acquired == 0), "Representative financial trend lost complete amounts or mixed confidence.");
        using var db = SqliteRuntime.Open(path, true);
        var bytes = SqliteRuntime.Long(db, "PRAGMA page_count") * SqliteRuntime.Long(db, "PRAGMA page_size");
        return new { Observations = count, FlowLegs = count, WriteMs = writeMs, First200Ms = pageMs, GroupedFirst200Ms = activityMs, AllPeriodDashboardMs = aggregateMs,
            MonthlyStatisticsMs = statisticsMs, MonthlyStatisticsRows = statistics.Rows.Length, MonthlyStatisticsManagedMemoryDeltaBytes = statisticsMemoryDelta,
            MonthlyFlowTrendMs = trendMs, MonthlyFlowTrendPoints = trend.Points.Length, MonthlyFlowTrendManagedMemoryDeltaBytes = trendMemoryDelta,
            ManagedMemoryDeltaBytes = GC.GetTotalMemory(true) - memoryBefore, PeakPendingBytes = maximumPendingBytes, DatabaseBytes = bytes,
            WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64, PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64 };
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeout = 5000)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate())
        { if (timer.ElapsedMilliseconds > timeout) throw new TimeoutException("Timed out waiting for test condition."); await Task.Delay(10); }
    }
}
