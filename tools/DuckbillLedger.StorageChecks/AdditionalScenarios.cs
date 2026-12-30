using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class AdditionalScenarios
{
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        Console.WriteLine("Checking browser workflows, receipts, schema protection and packaged native loading...");
        await BrowserAsync(root, check);
        await ReceiptsAndEmptyAsync(root, check);
        await SchemaProtectionAsync(root, check);
        await InFlightCancellationAsync(root, check);
        await StreamLoadedPluginAsync(root, check);
        // These are isolated managed loader checks, never a game/plugin load.
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var packaged = Path.GetFullPath(Path.Combine(repository, "src/DuckbillLedger.Plugin/bin/Debug"));
        for (var i = 0; i < 2; i++)
        {
            var context = new PackagedContext(packaged);
            try
            {
                var assembly = context.LoadFromAssemblyPath(Path.Combine(packaged, "DuckbillLedger.Infrastructure.dll"));
                var runtime = assembly.GetType(typeof(SqliteRuntime).FullName!)!;
                check((string)runtime.GetProperty("Version")!.GetValue(null)! == SqliteRuntime.Version &&
                    (string)runtime.GetProperty("NativePath")!.GetValue(null)! == Path.Combine(packaged, "DuckbillLedger.sqlite3.dll"), "Packaged native resolver used a different library.");
                var fixture = assembly.GetType(typeof(OfflineFixture).FullName!)!;
                var task = (Task<string>)fixture.GetMethod("CreateAsync")!.Invoke(null, [Path.Combine(root, "packaged-" + i), CancellationToken.None])!;
                var path = await task;
                var snapshot = await new LedgerReader(path, OfflineFixture.Character, LedgerPurpose.Offline).DashboardAsync(All);
                check(snapshot.Totals.Single(t => t.Asset.Id == 1).Acquired == 100, "Packaged dependencies did not execute writer/reader contract.");
            }
            finally { context.Unload(); }
        }
    }

    private static async Task BrowserAsync(string root, Action<bool, string> check)
    {
        var browser = new LedgerBrowser();
        browser.CreateOffline(Path.Combine(root, "browser"));
        await browser.PendingOperation;
        var state = browser.State;
        check(!state.Busy && state.Error is null && state.Purpose == LedgerPurpose.Offline && state.Path!.Contains("offline", StringComparison.Ordinal), "Browser did not open isolated offline fixture.");
        var d = state.Dashboard!;
        check(d.Totals.Single(t => t.Asset.Id == 1).Acquired == 100 && d.Totals.Single(t => t.Asset.Id == 1).Expended == 50,
            "Actual browser dashboard counted baseline, transfer or unverified retainer income.");
        check(d.Holdings.Where(h => h.Asset.Id == 1).Sum(h => h.Quantity) == 6050 && d.Holdings.Single(h => h.Asset.Id == 4220).Quantity == 0,
            "Browser current holdings or known zero incorrect.");
        check(d.UnconfirmedFlows == 2 && d.CleanShutdown && d.LastSavedAt is not null, "Browser did not surface unresolved evidence and storage state.");
        browser.Expand(state.Rows[0].Commit); await browser.PendingOperation;
        check(browser.State.Detail?.Original is not null && browser.State.Detail.Decisions.Length > 0, "Browser detail not connected to saved original.");
        browser.Refresh(All with { ItemId = 999 });
        browser.Refresh(All with { ItemId = 1 });
        await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter.ItemId == 1 && browser.State.Rows.Length > 0, "Stale cancelled query replaced newer filter result.");
        var csv = Path.Combine(root, "browser.csv");
        browser.Export(csv); await browser.PendingOperation;
        check(browser.State.Error is null && File.Exists(csv), "UI export path failed.");
        var backup = Path.Combine(root, "browser-backup");
        browser.Backup(backup, "{\"DefaultHistoryMonths\":3}"); await browser.PendingOperation;
        check(browser.State.Error is null && File.Exists(Path.Combine(backup, "manifest.json")), "UI backup path failed.");
        browser.PreviewRestore(backup); await browser.PendingOperation;
        check(browser.State.Restore?.RemovedObservations == 0, "UI restore preview failed.");
        browser.Restore(); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Dashboard?.Totals.Single(t => t.Asset.Id == 1).Acquired == 100, "UI restore workflow failed.");
        browser.Open(state.Path!, state.Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.Purpose == LedgerPurpose.Offline, "Offline fixture opened as a character DB.");
        browser.Refresh(All); browser.Cancel(); await browser.PendingOperation;
        check(!browser.State.Busy, "Cancelled UI job retained busy state.");
        await browser.StopAsync();
        browser.CreateOffline(Path.Combine(root, "after-stop"));
        check(browser.PendingOperation.IsCompleted && !Directory.Exists(Path.Combine(root, "after-stop")), "Browser shutdown admitted another writer job.");
        var logged = new List<Exception>();
        var loggedBrowser = new LedgerBrowser(reportError: error => { logged.Add(error); throw new IOException("injected logger failure"); });
        loggedBrowser.Open(Path.Combine(root, "missing-source.db"), state.Character, LedgerPurpose.Offline);
        await loggedBrowser.PendingOperation;
        check(logged.Count == 1 && logged[0].StackTrace is not null && loggedBrowser.State.Error is not null,
            "Browser did not report the complete operation exception.");
        loggedBrowser.Open(state.Path!, state.Character, LedgerPurpose.Offline); await loggedBrowser.PendingOperation;
        check(loggedBrowser.State.Error is null && loggedBrowser.State.Dashboard is not null,
            "Diagnostic logger failure poisoned subsequent browser operations.");
        await loggedBrowser.StopAsync();
    }

    private static async Task ReceiptsAndEmptyAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 42);
        var domain = new LedgerDomain("character", 42, 0);
        var asset = new AssetKey(AssetNamespace.Item, 1);
        var path = Path.Combine(root, "receipts", "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), character);
        var workspace = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline, new(BatchSize: 1, ShutdownMilliseconds: 150));
        var receipt = Guid.NewGuid();
        var flow = new FlowLeg(domain, asset, "Gil", true, FlowKind.Acquisition, 10, Confidence.Confirmed, true, "receipt", ReceiptId: receipt);
        CaptureEnvelope E(long seq, params FlowLeg[] flows) => new(character, new(session.Id, "receipt", seq), DateTimeOffset.UtcNow.AddMinutes(-1), seq, "receipt/v1", "proof", [], [.. flows]);
        workspace.TryEnqueue(E(1, flow)); workspace.TryEnqueue(E(2, flow));
        workspace.TryEnqueue(E(3, flow with { ReceiptId = Guid.NewGuid() }));
        await workspace.FlushAsync();
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var d = await reader.DashboardAsync(All);
        check(d.Totals.Single().Acquired == 20 && (await reader.HistoryAsync(All)).Items.Length == 3, "Receipt retries double counted, or identical independent trades merged.");
        var duplicate = await reader.DetailAsync(2);
        check(!duplicate.FlowVerified.Single() && duplicate.Decisions.Any(t => t.Contains("duplicate receipt", StringComparison.Ordinal)), "Duplicate receipt exclusion hidden from details.");
        var baseline = E(4) with { Updates = [new(domain, 1, true, true, [new(asset, "Gil", true, null, 100)])], Flows = [flow with { ReceiptId = Guid.NewGuid() }] };
        workspace.TryEnqueue(baseline); await workspace.FlushAsync();
        check((await reader.DashboardAsync(All)).Totals.Single().Acquired == 20, "Baseline counted as acquisition.");
        workspace.TryEnqueue(E(5) with { Updates = [new(domain, 2, true, true, [])] }); await workspace.FlushAsync();
        d = await reader.DashboardAsync(All);
        check(d.Holdings.IsEmpty && d.Coverage.Single().Coverage == DomainCoverage.LastKnown, "Complete empty snapshot was not distinguished from unknown.");
        var wrongOwner = E(6) with { Updates = [new(new("character", 43, 0), 1, true, true, [])] };
        check(workspace.TryEnqueue(wrongOwner) == AdmissionResult.Invalid, "Different character owner inside valid envelope admitted.");
        // Same stable observation with changed payload must preserve the first raw record and stall visibly.
        workspace.TryEnqueue(baseline with { Evidence = "conflicting retry" });
        await WaitAsync(() => workspace.Status.Error is not null);
        check(workspace.Status.Pending == 1 && (await reader.HistoryAsync(All)).Items.Length == 5, "Conflicting observation ID overwrote source or reported saved.");
        await workspace.DisposeAsync();
        check(!workspace.Status.CleanShutdown, "Conflicting unsaved observation marked clean.");
        check(LedgerDataManagement.Text("\ufeff\0 =1").StartsWith("\"'", StringComparison.Ordinal), "Control/BOM-prefixed CSV formula unprotected.");
    }

    private static async Task SchemaProtectionAsync(string root, Action<bool, string> check)
    {
        var path = await OfflineFixture.CreateAsync(Path.Combine(root, "schema"));
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "PRAGMA user_version=999");
        var before = await File.ReadAllBytesAsync(path);
        var failed = false;
        try { await using var _ = await LedgerWorkspace.OpenAsync(path, new(Guid.NewGuid(), OfflineFixture.Character), LedgerPurpose.Offline); }
        catch (NotSupportedException) { failed = true; }
        var after = await File.ReadAllBytesAsync(path);
        check(failed && before.SequenceEqual(after), "Newer DB version was modified or reinitialized.");
        var broken = Path.Combine(root, "corrupt.db"); await File.WriteAllTextAsync(broken, "not a database");
        failed = false;
        try { await using var _ = await LedgerWorkspace.OpenAsync(broken, new(Guid.NewGuid(), OfflineFixture.Character), LedgerPurpose.Offline); }
        catch (Microsoft.Data.Sqlite.SqliteException) { failed = true; }
        check(failed && await File.ReadAllTextAsync(broken) == "not a database", "Corrupt database overwritten.");
        var valid = await OfflineFixture.CreateAsync(Path.Combine(root, "backup-errors"));
        var reader = new LedgerReader(valid, OfflineFixture.Character, LedgerPurpose.Offline);
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "truncated-backup"));
        using (var file = new FileStream(Path.Combine(backup.Directory, "ledger.db"), FileMode.Open, FileAccess.Write)) file.SetLength(100);
        failed = false;
        try { await LedgerDataManagement.ValidateBackupAsync(backup.Directory, OfflineFixture.Character, LedgerPurpose.Offline); }
        catch (InvalidDataException) { failed = true; }
        check(failed && (await reader.DashboardAsync(All)).Totals.Length > 0, "Truncated backup accepted or active DB affected.");
        var byteLimited = await LedgerWorkspace.OpenAsync(Path.Combine(root, "byte-limit", "ledger.db"), new(Guid.NewGuid(), OfflineFixture.Character), LedgerPurpose.Offline, new(QueueBytes: 4096));
        var huge = new CaptureEnvelope(byteLimited.Session.Character, new(byteLimited.Session.Id, "large", 1), DateTimeOffset.UtcNow, 1, "test", new string('x', 4096), [], []);
        check(byteLimited.TryEnqueue(huge) == AdmissionResult.QueueFull && byteLimited.Status.PendingBytes <= 4096, "Queue byte budget ignored.");
        await byteLimited.DisposeAsync();
        check(byteLimited.Status.CleanShutdown, "Queue-independent gap could not drain on shutdown.");
    }

    private static async Task WaitAsync(Func<bool> test)
    { var timer = System.Diagnostics.Stopwatch.StartNew(); while (!test()) { if (timer.ElapsedMilliseconds > 5000) throw new TimeoutException(); await Task.Delay(10); } }

    private static async Task InFlightCancellationAsync(string root, Action<bool, string> check)
    {
        var path = await OfflineFixture.CreateAsync(Path.Combine(root, "inflight-cancel"));
        var reader = new LedgerReader(path, OfflineFixture.Character, LedgerPurpose.Offline);
        using var started = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var query = reader.ReadAsync(db =>
        {
            started.Set();
            return SqliteRuntime.Long(db, "WITH RECURSIVE counter(x) AS (VALUES(0) UNION ALL SELECT x+1 FROM counter WHERE x<100000000) SELECT sum(x) FROM counter");
        }, cancel.Token);
        check(started.Wait(5000), "Long query did not start.");
        await Task.Delay(20); cancel.Cancel();
        var cancelled = false;
        try { await query.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { cancelled = true; }
        check(cancelled && (await reader.HistoryAsync(All)).Items.Length > 0, "In-flight SQLite cancellation failed or leaked a reader slot.");
        var month = HistoryRange.RecentMonths(new DateTimeOffset(2026, 3, 31, 0, 0, 0, TimeSpan.FromHours(9)), 1);
        check(month.FromUtc == new DateTimeOffset(2026, 2, 28, 0, 0, 0, TimeSpan.FromHours(9)).ToUniversalTime(), "Calendar month / timezone boundary failed.");
    }

    private static async Task StreamLoadedPluginAsync(string root, Action<bool, string> check)
    {
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var packaged = Path.GetFullPath(Path.Combine(repository, "src/DuckbillLedger.Plugin/bin/Debug"));
        for (var i = 0; i < 2; i++)
        {
            var context = new StreamPackagedContext(packaged);
            try
            {
                var assembly = context.LoadFromAssemblyName(new AssemblyName("DuckbillLedger.Infrastructure"));
                check(string.IsNullOrEmpty(assembly.Location), "Stream loader unexpectedly exposed a physical assembly Location.");
                // The host knows the registered plugin path even when managed assemblies are
                // loaded from streams. Configure it before the first database operation.
                var runtime = assembly.GetType(typeof(SqliteRuntime).FullName!)!;
                runtime.GetMethod("ConfigureNativeDirectory")!.Invoke(null, [packaged]);
                var fixture = assembly.GetType(typeof(OfflineFixture).FullName!)!;
                var path = await (Task<string>)fixture.GetMethod("CreateAsync")!.Invoke(null,
                    [Path.Combine(root, "stream-loaded-" + i), CancellationToken.None])!;
                var snapshot = await new LedgerReader(path, OfflineFixture.Character, LedgerPurpose.Offline).DashboardAsync(All);
                check(snapshot.Totals.Single(t => t.Asset.Id == 1).Acquired == 100 && snapshot.CleanShutdown,
                    "Stream-loaded plugin did not create/open its offline fixture through the production writer.");
                check((string)runtime.GetProperty("NativePath")!.GetValue(null)! == Path.Combine(packaged, "DuckbillLedger.sqlite3.dll"),
                    "Stream-loaded plugin resolved SQLite outside the host-provided plugin folder.");
                runtime.GetMethod("ConfigureNativeDirectory")!.Invoke(null, [packaged]);
                var refused = false;
                try { runtime.GetMethod("ConfigureNativeDirectory")!.Invoke(null, [Path.GetDirectoryName(packaged)!]); }
                catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException) { refused = true; }
                check(refused, "Initialized SQLite provider accepted a different native directory.");
            }
            finally { context.Unload(); }
        }
    }

    private sealed class StreamPackagedContext(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            if (!File.Exists(path)) return null;
            using var bytes = File.OpenRead(path);
            return LoadFromStream(bytes);
        }
    }

    private sealed class PackagedContext(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        { var path = Path.Combine(directory, name.Name + ".dll"); return File.Exists(path) ? LoadFromAssemblyPath(path) : null; }
    }
}
