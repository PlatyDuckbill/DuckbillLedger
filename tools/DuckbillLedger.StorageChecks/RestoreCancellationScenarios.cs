using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class RestoreCancellationScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        foreach (var mode in new[] { "before", "after", "clear", "supersede", "supersede-cancel", "refresh-failure" })
            await ScenarioAsync(Path.Combine(root, "restore-cancellation", mode), mode, check);
        Console.WriteLine("Restore pre-commit cancellation, committed outcome and superseding-view checks passed.");
    }

    private static async Task ScenarioAsync(string folder, string mode, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9621);
        var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), character);
        var projector = new CharacterInventoryProjector(2000); projector.Begin(session);
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        BackupResult backup;
        try
        {
            writer.TryEnqueue(projector.Project(new(null, 10), DateTimeOffset.UtcNow.AddMinutes(-1), 1).Observation!);
            await writer.FlushAsync();
            backup = await LedgerDataManagement.BackupAsync(new(path, character, LedgerPurpose.Character), Path.Combine(folder, "backup"));
            writer.TryEnqueue(projector.Project(new(null, 20), DateTimeOffset.UtcNow.AddSeconds(-30), 2).Observation!);
            await writer.FlushAsync();
        }
        finally { await writer.DisposeAsync(); }
        LedgerBrowser browser = null!;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var csv = Path.Combine(folder, "after.csv");
        browser = new LedgerBrowser(3, null, null, true, async (reader, preview, token) =>
        {
            if (mode == "before") browser.Cancel();
            var result = await LedgerDataManagement.RestoreForChecksAsync(reader, preview, () =>
            {
                if (mode == "after") browser.Cancel();
                if (mode == "clear") browser.ClearRestorePreview();
                if (mode.StartsWith("supersede", StringComparison.Ordinal))
                {
                    browser.ClearRestorePreview();
                    browser.Export(csv);
                    if (mode == "supersede-cancel") browser.Cancel();
                    queued.SetResult();
                }
            }, token);
            // Make only the just-restored fixture unavailable after backend validation succeeds.
            // This exercises view refresh failure without failing/rolling back the physical restore.
            if (mode == "refresh-failure") File.Move(path, path + ".unavailable");
            return result;
        });
        try
        {
            browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
            browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Dashboard?.Holdings.Single().Quantity == 20 && browser.CanRestoreFrom(backup.Directory),
                mode + ": restore fixture did not reach validated original view.");
            browser.Restore(backup.Directory);
            var restore = browser.PendingOperation;
            await restore;
            if (mode.StartsWith("supersede", StringComparison.Ordinal))
            {
                await queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await browser.PendingOperation;
            }
            if (mode == "refresh-failure")
            {
                check(!browser.State.Busy && browser.State.Error?.Contains("Restore completed", StringComparison.Ordinal) == true &&
                    browser.State.Dashboard is null && browser.State.Rows.IsEmpty && browser.State.AssetTotals.IsEmpty && browser.State.CaptureScope is null &&
                    browser.State.Artifact is { Kind: DataArtifactKind.PreservedOriginal } && File.Exists(browser.State.Artifact.Path),
                    "Post-commit read failure lost the preserved result or left stale balances visible.");
                File.Move(path + ".unavailable", path);
                browser.Refresh(); await browser.PendingOperation;
            }
            var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
            var actual = await new LedgerReader(path, character, LedgerPurpose.Character).DashboardAsync(all);
            check(!browser.State.Busy && browser.State.Error is null && actual.Holdings.Single().Quantity == (mode == "before" ? 20 : 10),
                mode + ": cancellation changed the committed/uncommitted restore outcome.");
            if (mode == "before")
            {
                check(browser.State.Dashboard?.Holdings.Single().Quantity == 20 && browser.State.Artifact is null && !Directory.EnumerateFiles(folder, "*.preserved-*").Any(),
                    "Pre-commit cancellation replaced data or published a preserved-original result.");
            }
            else if (mode == "supersede")
            {
                check(browser.State.Dashboard?.Holdings.Single().Quantity == 10 && browser.State.Restore is null &&
                    browser.State.Artifact is { Kind: DataArtifactKind.Csv } && File.Exists(csv) && browser.State.CaptureScope is not null,
                    "Superseding export republished the snapshot prepared before committed restore.");
            }
            else if (mode == "supersede-cancel")
            {
                check(browser.State.Dashboard is null && browser.State.Rows.IsEmpty && browser.State.AssetTotals.IsEmpty && browser.State.CaptureScope is null,
                    "Cancelled successor left old balances visible after committed restore.");
                browser.Refresh(); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Dashboard?.Holdings.Single().Quantity == 10,
                    "Refresh did not recover current view after superseding cancellation.");
            }
            else
            {
                check(browser.State.Dashboard?.Holdings.Single().Quantity == 10 && browser.State.Restore is null &&
                    browser.State.Artifact is { Kind: DataArtifactKind.PreservedOriginal } && File.Exists(browser.State.Artifact.Path),
                    mode + ": committed restore cancellation hid fresh balances or original preservation path.");
                var preserved = await new LedgerReader(browser.State.Artifact!.Path, character, LedgerPurpose.Character).DashboardAsync(all);
                check(preserved.Holdings.Single().Quantity == 20 && browser.State.CaptureScope is not null,
                    mode + ": preserved original or refreshed derived view did not match committed restore.");
            }
            Console.WriteLine($"Restore cancellation {mode}: disk={actual.Holdings.Single().Quantity}; view={browser.State.Dashboard?.Holdings.Single().Quantity}; output={browser.State.Artifact?.Kind}");
        }
        finally { await browser.StopAsync(); }
    }
}
