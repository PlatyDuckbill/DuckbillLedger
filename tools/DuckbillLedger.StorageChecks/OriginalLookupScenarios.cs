using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class OriginalLookupScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "original-lookup"); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "ledger.db");
        var character = new CharacterKey(GameRegion.Korea, 9964); var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddMinutes(-1); var gil = new AssetKey(AssetNamespace.Item, 1);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        void Store(CaptureEnvelope original) { if (writer.TryEnqueue(original) != AdmissionResult.Accepted) throw new InvalidOperationException("Lookup fixture admission failed."); }
        for (var i = 0; i < 205; i++) Store(new(character, new(session.Id, CharacterInventoryProjector.Source, i + 1), at.AddMilliseconds(i), i + 1,
            "current-view", "Synthetic lookup original", [new(wallet, 1, i == 0, true, [new(gil, "Gil", true, i == 0 ? null : 1000 + i - 1, 1000 + i)])], []));
        var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 2244, CauseActor.Local, gil, 1, 0, at.AddMilliseconds(1), 2);
        Store(new(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []));
        var secondLog = log with { Id = log.Id with { Sequence = 2 }, Receipt = Guid.NewGuid() };
        Store(new(character, secondLog.Id, secondLog.ObservedAt, secondLog.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(secondLog), [], []));
        await writer.FlushAsync();
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var all = new HistoryFilter(new(at.AddDays(-1), at.AddDays(1)));
        var page = await reader.HistoryAsync(all); var older = await reader.HistoryAsync(all, cursor: page.Next);
        var target = older.Items.Single(row => row.Id.Source == CharacterInventoryProjector.Source && row.Id.Sequence == 2);
        var logCommit = page.Items.Concat(older.Items).Single(row => row.Id == log.Id).Commit;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); CancellationToken heldToken = default;
        var browser = new LedgerBrowser(saveAnnotation: async (_, _, token) => { heldToken = token; entered.TrySetResult(); await release.Task; throw new OperationCanceledException(); });
        try
        {
            check(!browser.TryOpenOriginal(null!, target.Commit), "Unprepared original lookup admitted.");
            browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
            var view = browser.State.Dashboard!; var rows = browser.State.Rows; var activities = browser.State.Activities; var filter = browser.State.Filter;
            check(!rows.Any(row => row.Commit == target.Commit), "Original lookup fixture did not cross first200 boundary.");
            var operation = browser.PendingOperation;
            check(!browser.TryOpenOriginal(view with { }, target.Commit) && ReferenceEquals(operation, browser.PendingOperation), "Equal-value stale lookup started work.");
            foreach (var invalid in new[] { 0L, -1L, long.MaxValue, view.Fence + 1 })
                check(!browser.TryOpenOriginal(view, invalid) && ReferenceEquals(operation, browser.PendingOperation), "Invalid/future original number started work.");
            check(browser.TryOpenOriginal(view, target.Commit), "Valid original outside first200 was rejected."); await browser.PendingOperation;
            var found = browser.State.OriginalLookup!;
            check(found.Detail?.Item.Commit == target.Commit && found.Logs?.Logs.Any(row => row.Log?.LogId == 2244) == true,
                "Number lookup did not open original plus independent cause logs.");
            check(found.Dataset == view.Dataset && found.Revision == view.Revision && found.Fence == view.Fence, "Original lookup lost saved source binding.");
            check(browser.State.Rows == rows && browser.State.Activities == activities && browser.State.Filter == filter &&
                ReferenceEquals(browser.State.Dashboard, view), "Original lookup changed filters, pages or dashboard.");
            browser.Refresh(new(new(at.AddDays(1), at.AddDays(2)), 9999, "character:00000000000026ec:0"), false); await browser.PendingOperation;
            view = browser.State.Dashboard!;
            check(browser.State.Rows.IsEmpty && browser.TryOpenOriginal(view, target.Commit), "Out-of-filter original could not be inspected by explicit number.");
            await browser.PendingOperation;
            check(browser.State.OriginalLookup?.Detail?.Item.Id == target.Id && browser.State.Rows.IsEmpty && browser.State.Filter.ItemId == 9999,
                "Explicit out-of-filter lookup changed list scope or returned a different original.");
            browser.SaveAnnotation(target, 0, UserClassification.Other, "held synthetic operation; no write"); await entered.Task;
            operation = browser.PendingOperation;
            check(!browser.TryOpenOriginal(view, target.Commit) && ReferenceEquals(operation, browser.PendingOperation) && !heldToken.IsCancellationRequested &&
                browser.State.OriginalLookup is not null, "Lookup cancelled held user work or cleared a prepared result on rejection.");
            release.TrySetResult(); await operation;
            browser.Refresh(all, false); await browser.PendingOperation;
            view = browser.State.Dashboard!;
            check(browser.State.OriginalLookup is null && !browser.TryOpenOriginal(view with { }, target.Commit), "Refresh retained stale lookup/admitted stale snapshot.");
            check(browser.TryOpenOriginal(view, target.Commit), "Fresh lookup retry rejected."); await browser.PendingOperation;
            browser.Refresh(); await browser.PendingOperation; var fresh = browser.State.Dashboard!;
            operation = browser.PendingOperation;
            check(!browser.TryOpenOriginal(view, target.Commit) && ReferenceEquals(operation, browser.PendingOperation), "Same-fence refreshed source admitted stale draw frame.");
            check(browser.TryOpenOriginal(fresh, target.Commit), "Matching refreshed original rejected.");
            browser.ResetFilters(); await browser.PendingOperation;
            check(browser.State.OriginalLookup is null && browser.State.Error is null && !browser.State.Busy, "Replaced lookup published old detail or poisoned query.");
            // Deliberate missing record only in synthetic offline database; metadata/fence remain valid.
            using (var db = SqliteRuntime.Open(path, false))
            using (var delete = SqliteRuntime.Command(db, "DELETE FROM Observations WHERE commit_id=$c", ("$c", logCommit))) delete.ExecuteNonQuery();
            fresh = browser.State.Dashboard!; var missing = logCommit;
            check(browser.TryOpenOriginal(fresh, missing), "Missing-in-fence number was not admitted for explicit not-found result."); await browser.PendingOperation;
            check(browser.State.OriginalLookup is { Detail: null, Logs: null } notFound && notFound.Commit == missing && browser.State.Error is null,
                "Missing original left old detail or generic operation error.");
            browser.Backup(Path.Combine(folder, "backup")); await browser.PendingOperation;
            browser.PreviewRestore(Path.Combine(folder, "backup")); await browser.PendingOperation;
            operation = browser.PendingOperation;
            check(browser.State.Restore is not null && !browser.TryOpenOriginal(browser.State.Dashboard!, target.Commit) &&
                ReferenceEquals(operation, browser.PendingOperation), "Original lookup replaced restore preview.");
            browser.ClearRestorePreview();
            browser.CreateOffline(Path.Combine(folder, "second-source")); await browser.PendingOperation;
            operation = browser.PendingOperation;
            check(!browser.TryOpenOriginal(fresh, target.Commit) && ReferenceEquals(operation, browser.PendingOperation) && browser.State.OriginalLookup is null,
                "Original lookup crossed source or retained old result.");
            await browser.StopAsync(); operation = browser.PendingOperation;
            check(!browser.TryOpenOriginal(browser.State.Dashboard!, 1) && ReferenceEquals(operation, browser.PendingOperation), "Stopped browser started original lookup.");
        }
        finally { release.TrySetResult(); await browser.StopAsync(); }
    }
}
