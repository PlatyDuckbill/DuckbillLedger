using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using System.Text;
using System.Text.Json;

internal static class BackupWorkflowScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9620);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "backup-workflow");
        var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = new CharacterInventoryProjector(2000); p.Begin(session);
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        BackupResult backup;
        try
        {
            writer.TryEnqueue(p.Project(new(null, 10), At, 1).Observation!); await writer.FlushAsync();
            backup = await LedgerDataManagement.BackupAsync(new(path, Character, LedgerPurpose.Character), Path.Combine(folder, "backups", "a"));
            writer.TryEnqueue(p.Project(new(null, 20), At.AddSeconds(1), 2).Observation!); await writer.FlushAsync();
        }
        finally { await writer.DisposeAsync(); }
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        try
        {
            browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Restore?.RemovedObservations == 1, "Initial restore preview failed.");
            browser.PreviewRestore(Path.Combine(folder, "missing-backup")); await browser.PendingOperation;
            Console.WriteLine($"Failed replacement preview fixture: Error={browser.State.Error is not null}; OldPreviewRetained={browser.State.Restore is not null}");
            check(browser.State.Error is not null && browser.State.Restore is null,
                "A failed new restore preview left the previously approved backup active.");
            await CatalogAsync(folder, path, backup, check);
            await BrowserActionsAsync(folder, path, backup, browser, check);
        }
        finally { await browser.StopAsync(); }
        Console.WriteLine("Backup metadata catalog, selection/preview binding, output paths and restore workflow checks passed.");
    }

    private static async Task CatalogAsync(string folder, string path, BackupResult backup, Action<bool, string> check)
    {
        var root = Path.GetDirectoryName(backup.Directory)!;
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var copy = Path.Combine(root, "b"); Directory.CreateDirectory(copy);
        File.Copy(Path.Combine(backup.Directory, "ledger.db"), Path.Combine(copy, "ledger.db"));
        await File.WriteAllTextAsync(Path.Combine(copy, "manifest.json"), JsonSerializer.Serialize(backup.Manifest with { CreatedAt = backup.Manifest.CreatedAt.AddDays(1) }, SqliteRuntime.Json), Encoding.Unicode);
        async Task FakeAsync(string name, BackupManifest manifest, string body = "metadata only fixture")
        {
            var target = Path.Combine(root, name); Directory.CreateDirectory(target);
            await File.WriteAllTextAsync(Path.Combine(target, "manifest.json"), JsonSerializer.Serialize(manifest, SqliteRuntime.Json));
            await File.WriteAllTextAsync(Path.Combine(target, "ledger.db"), body);
        }
        await FakeAsync("corrupt-body", backup.Manifest);
        await FakeAsync("other-character", backup.Manifest with { CharacterId = "0000000000009999" });
        await FakeAsync("offline-data", backup.Manifest with { Purpose = LedgerPurpose.Offline });
        await FakeAsync("different-dataset", backup.Manifest with { Dataset = Guid.NewGuid() });
        await FakeAsync("future-schema", backup.Manifest with { Schema = 999 });
        await FakeAsync("sidecars", backup.Manifest);
        await File.WriteAllTextAsync(Path.Combine(root, "sidecars", "ledger.db-wal"), "not standalone");
        foreach (var (name, content) in new[] { ("broken-json", "{broken"), ("oversized", new string(' ', BackupManifestFile.MaximumBytes + 1)) })
        {
            Directory.CreateDirectory(Path.Combine(root, name));
            await File.WriteAllTextAsync(Path.Combine(root, name, "manifest.json"), content);
        }
        Directory.CreateDirectory(Path.Combine(root, "inflight.partial-offline"));
        var before = (await reader.HistoryAsync(new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1))))).Fence;
        var catalog = await BackupCatalog.ListAsync(root, reader, backup.Manifest.Dataset);
        check(catalog.RootExists && !catalog.Truncated && catalog.Excluded == 2 && catalog.Skipped == 1 && catalog.Items.Length == 8,
            "Catalog did not separate other identities, staging folders or invalid metadata.");
        check(catalog.Items[0].Directory == copy && catalog.Items[0].State == BackupCandidateState.Candidate,
            "UTF16/BOM manifest or stable newest-first candidate ordering regressed.");
        check(catalog.Items.Single(i => Path.GetFileName(i.Directory) == "different-dataset").State == BackupCandidateState.DifferentDataset &&
            catalog.Items.Single(i => Path.GetFileName(i.Directory) == "future-schema").State == BackupCandidateState.UnsupportedFormat,
            "Dataset/schema mismatch was advertised as a restore candidate.");
        check(new[] { "sidecars", "broken-json", "oversized" }.All(name => catalog.Items.Single(i => Path.GetFileName(i.Directory) == name).State == BackupCandidateState.Invalid),
            "Malformed/oversized/incomplete backup aborted discovery or became a candidate.");
        check(catalog.Items.Single(i => Path.GetFileName(i.Directory) == "corrupt-body").State == BackupCandidateState.Candidate,
            "Metadata-only discovery unexpectedly scanned or validated database contents.");
        var rejected = false;
        try { await LedgerDataManagement.PreviewRestoreAsync(reader, Path.Combine(root, "corrupt-body")); }
        catch (InvalidDataException) { rejected = true; }
        check(rejected && (await reader.HistoryAsync(new(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1))))).Fence == before,
            "Unverified metadata candidate bypassed full preview validation or changed original data.");
        check((await LedgerDataManagement.ValidateBackupAsync(copy, Character, LedgerPurpose.Character)).Dataset == backup.Manifest.Dataset,
            "Bounded shared manifest reader broke valid encoded backup interoperability.");
        var empty = await BackupCatalog.ListAsync(Path.Combine(folder, "no-backups"), reader, backup.Manifest.Dataset);
        check(!empty.RootExists && empty.Items.IsEmpty && empty.Scanned == 0, "Absent backup root was confused with a populated catalog.");
        var many = Path.Combine(folder, "catalog-limit"); Directory.CreateDirectory(many);
        for (var index = 0; index <= BackupCatalog.MaximumDirectories; index++) Directory.CreateDirectory(Path.Combine(many, index.ToString("D4")));
        var limited = await BackupCatalog.ListAsync(many, reader, backup.Manifest.Dataset);
        check(limited.Truncated && limited.Scanned == BackupCatalog.MaximumDirectories && limited.Items.Length == BackupCatalog.MaximumItems,
            "Backup scan/display bounds were not enforced.");
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var cancelled = false;
        try { await BackupCatalog.ListAsync(root, reader, backup.Manifest.Dataset, cancellation.Token); }
        catch (OperationCanceledException) { cancelled = true; }
        check(cancelled, "Cancelled catalog enumeration performed a successful listing.");
    }

    private static async Task BrowserActionsAsync(string folder, string path, BackupResult backup, LedgerBrowser browser, Action<bool, string> check)
    {
        var root = Path.GetDirectoryName(backup.Directory)!;
        browser.LoadBackups(root); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Backups is { Character.ContentId: 9620, Purpose: LedgerPurpose.Character } &&
            browser.State.Backups.Dataset == backup.Manifest.Dataset, "Catalog did not reach current browser identity.");
        browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
        check(browser.CanRestoreFrom(backup.Directory) && browser.CanRestoreFrom(backup.Directory + Path.DirectorySeparatorChar) &&
            !browser.CanRestoreFrom(Path.Combine(root, "b")), "Restore approval was not bound to the validated directory.");
        browser.ClearRestorePreview();
        check(browser.State.Restore is null && !browser.CanRestoreFrom(backup.Directory), "Selecting/editing a backup retained old restore approval.");
        browser.PreviewRestore(backup.Directory); browser.ClearRestorePreview(); await browser.PendingOperation;
        check(browser.State.Restore is null && !browser.State.Busy, "Cancelled preview reappeared after selection invalidation.");
        browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
        var csv = Path.Combine(folder, "selected.csv");
        browser.Export(csv); browser.ClearRestorePreview(); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Restore is null && browser.State.Artifact is { Kind: DataArtifactKind.Csv } && File.Exists(csv),
            "Clearing preview cancelled unrelated output or a finishing job restored stale approval.");
        var generated = Path.Combine(root, "browser-created");
        browser.Backup(generated); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Artifact is { Kind: DataArtifactKind.Backup } && browser.State.Artifact.Path == generated,
            "Completed backup did not expose its typed output directory.");
        browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
        browser.Restore(Path.Combine(root, "b")); await browser.PendingOperation;
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
        check(browser.State.Error is not null && (await reader.DashboardAsync(all)).Holdings.Single().Quantity == 20,
            "Mismatched selected directory restored the previously previewed backup.");
        // Discovery is not an approval: failed/corrupt new selection clears the prior valid preview.
        browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
        browser.PreviewRestore(Path.Combine(root, "corrupt-body")); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.Restore is null, "Corrupt candidate retained prior approval.");

        var alternate = Path.Combine(folder, "same-dataset-copy.db"); File.Copy(path, alternate);
        browser.LoadBackups(root); await browser.PendingOperation;
        browser.Open(alternate, Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Backups is null && browser.State.Artifact is null && browser.State.Restore is null,
            "Source switch with the same dataset retained output/backup/preview state.");
        browser.LoadBackups(root);
        var offline = await OfflineFixture.CreateAsync(Path.Combine(folder, "offline"));
        browser.Open(offline, OfflineFixture.Character, LedgerPurpose.Offline); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Backups is null && browser.State.Artifact is null && browser.State.Restore is null,
            "Cancelled old catalog crossed into synthetic offline data.");
        browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        // Case of hexadecimal text is not a different digest; preserve existing validation semantics.
        var manifestPath = Path.Combine(backup.Directory, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(backup.Manifest with { Sha256 = backup.Manifest.Sha256.ToLowerInvariant() }, SqliteRuntime.Json));
        browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
        check(browser.State.Error is null && browser.CanRestoreFrom(backup.Directory), "Valid lowercase digest backup preview was rejected.");
        browser.Restore(backup.Directory); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Artifact is { Kind: DataArtifactKind.PreservedOriginal } &&
            File.Exists(browser.State.Artifact.Path) && (await reader.DashboardAsync(all)).Holdings.Single().Quantity == 10,
            "Selected closed restore failed digest interoperability/original preservation/output binding.");
    }
}
