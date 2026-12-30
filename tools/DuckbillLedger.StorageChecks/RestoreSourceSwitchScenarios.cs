using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure;
using DuckbillLedger.Infrastructure.Storage;

internal static class RestoreSourceSwitchScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        foreach (var mode in new[] { "open", "offline", "catalog" })
            await ScenarioAsync(Path.Combine(root, "restore-source-switch", mode), mode, check);
    }

    private static async Task ScenarioAsync(string folder, string mode, Action<bool, string> check)
    {
        var config = Path.Combine(folder, "config"); var paths = new LedgerPaths(config);
        var character = new CharacterKey(GameRegion.Korea, 9622);
        var other = new CharacterKey(GameRegion.Korea, 9623);
        var path = paths.DatabaseFor(character); var otherPath = paths.DatabaseFor(other);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var projector = new CharacterInventoryProjector(2000); projector.Begin(session);
        BackupResult backup;
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character))
        {
            writer.TryEnqueue(projector.Project(new(null, 10), DateTimeOffset.UtcNow.AddMinutes(-1), 1).Observation!);
            await writer.FlushAsync();
            backup = await LedgerDataManagement.BackupAsync(new(path, character, LedgerPurpose.Character), Path.Combine(folder, "backup"));
            writer.TryEnqueue(projector.Project(new(null, 20), DateTimeOffset.UtcNow.AddSeconds(-30), 2).Observation!);
            await writer.FlushAsync();
        }
        var otherSession = new LedgerSession(Guid.NewGuid(), other);
        projector.Begin(otherSession);
        await using (var writer = await LedgerWorkspace.OpenAsync(otherPath, otherSession, LedgerPurpose.Character))
        {
            writer.TryEnqueue(projector.Project(new(null, 70), DateTimeOffset.UtcNow.AddMinutes(-1), 1).Observation!);
            await writer.FlushAsync();
        }
        LedgerBrowser browser = null!;
        RestoreResult? committed = null;
        browser = new LedgerBrowser(3, null, null, true, async (reader, preview, token) =>
        {
            // Backend replacement and verification complete first. Only the old view source
            // is then removed; a new-source job must not depend on reading it again.
            committed = await LedgerDataManagement.RestoreClosedAsync(reader, preview, token);
            File.Move(path, path + ".unavailable");
            if (mode == "open") browser.Open(otherPath, other, LedgerPurpose.Character);
            else if (mode == "offline") browser.CreateOffline(Path.Combine(folder, "offline"));
            else browser.LoadStoredLedgers(config);
            return committed;
        });
        try
        {
            browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
            browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
            check(browser.State.Error is null && browser.CanRestoreFrom(backup.Directory), mode + ": missing restore setup.");
            browser.Restore(backup.Directory); var restore = browser.PendingOperation;
            await restore; await browser.PendingOperation;
            Console.WriteLine($"Restore source switch {mode}: Error={browser.State.Error}; Purpose={browser.State.Purpose}; Ready={browser.State.Dashboard is not null}");
            check(committed is not null && browser.State.Error is null && !browser.State.Busy,
                mode + ": successor could not recover independently from unavailable restored source.");
            if (mode == "open")
                check(browser.State.Character == other && browser.State.Dashboard?.Holdings.Single().Quantity == 70 && browser.State.Artifact is null && browser.State.Restore is null,
                    "Opening another character retained old restore data or lost the new source.");
            else if (mode == "offline")
                check(browser.State.Purpose == LedgerPurpose.Offline && browser.State.Character == OfflineFixture.Character && browser.State.Dashboard is not null && browser.State.Artifact is null,
                    "Creating an offline fixture depended on the old restored source or retained its output.");
            else
            {
                check(browser.State.StoredLedgers?.Items.Single(c => c.Character == other).Readable == true && browser.State.Dashboard is null && browser.State.Rows.IsEmpty &&
                    browser.State.AssetTotals.IsEmpty && browser.State.CaptureScope is null && browser.State.Restore is null,
                    "Independent catalog failed or republished balances prepared before restore.");
                browser.Open(otherPath, other, LedgerPurpose.Character); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Character == other && browser.State.Dashboard?.Holdings.Single().Quantity == 70,
                    "Catalog could not open a healthy source after old source became unavailable.");
            }
            var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
            var restored = await new LedgerReader(path + ".unavailable", character, LedgerPurpose.Character).DashboardAsync(all);
            check(restored.Holdings.Single().Quantity == 10 && Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.preserved-*").Any(),
                "Independent successor changed the restored data or lost preserved original.");
        }
        finally { await browser.StopAsync(); }
    }
}
