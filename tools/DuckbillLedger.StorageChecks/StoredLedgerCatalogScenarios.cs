using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Infrastructure;
using DuckbillLedger.Infrastructure.Storage;

internal static class StoredLedgerCatalogScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var config = Path.Combine(root, "stored-ledgers"); var paths = new LedgerPaths(config);
        var a = new CharacterKey(GameRegion.Korea, 94301); var b = new CharacterKey(GameRegion.Korea, 94302);
        var aSession = new LedgerSession(Guid.NewGuid(), a);
        var aWriter = await LedgerWorkspace.OpenAsync(paths.DatabaseFor(a), aSession, LedgerPurpose.Character);
        var projection = new CharacterInventoryProjector(2000); projection.Begin(aSession);
        aWriter.TryEnqueue(projection.Project(new(null, 10), DateTimeOffset.UtcNow.AddMinutes(-1), 1).Observation!); await aWriter.FlushAsync();
        async Task CreateAsync(ulong id, LedgerPurpose purpose = LedgerPurpose.Character)
        {
            var character = new CharacterKey(GameRegion.Korea, id); var session = new LedgerSession(Guid.NewGuid(), character);
            await using var writer = await LedgerWorkspace.OpenAsync(paths.DatabaseFor(character), session, purpose);
            var p = new CharacterInventoryProjector(2000); p.Begin(session);
            writer.TryEnqueue(p.Project(new(null, 20), DateTimeOffset.UtcNow.AddMinutes(-1), 1).Observation!); await writer.FlushAsync();
        }
        await CreateAsync(b.ContentId); await CreateAsync(94303, LedgerPurpose.Offline);
        var bPath = paths.DatabaseFor(b);
        using (var db = SqliteRuntime.Open(bPath, false))
        {
            SqliteRuntime.Execute(db, "UPDATE Observations SET committed=$at", ("$at", DateTimeOffset.UtcNow.AddDays(1).UtcTicks));
            SqliteRuntime.Execute(db, "DROP INDEX ix_history_confidence");
        }
        var bytes = await File.ReadAllBytesAsync(bPath);
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(bPath)!)!;
        Directory.CreateDirectory(Path.Combine(parent, "notes")); Directory.CreateDirectory(Path.Combine(parent, "0000000000000000"));
        string Copy(ulong id)
        {
            var target = paths.DatabaseFor(new(GameRegion.Korea, id)); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(bPath, target); return target;
        }
        var future = Copy(94304); using (var db = SqliteRuntime.Open(future, false)) SqliteRuntime.Execute(db, "PRAGMA user_version=999");
        Copy(94305); // A folder cannot rename the actual owner stored in the metadata.
        var absent = paths.DatabaseFor(new(GameRegion.Korea, 94306)); Directory.CreateDirectory(Path.GetDirectoryName(absent)!);
        var wrongApp = Copy(94307); using (var db = SqliteRuntime.Open(wrongApp, false)) SqliteRuntime.Execute(db, "PRAGMA application_id=0");
        var corrupt = paths.DatabaseFor(new(GameRegion.Korea, 94308)); Directory.CreateDirectory(Path.GetDirectoryName(corrupt)!); await File.WriteAllTextAsync(corrupt, "not a ledger");
        await CreateAsync(94309); using (var db = SqliteRuntime.Open(paths.DatabaseFor(new(GameRegion.Korea, 94309)), false)) SqliteRuntime.Execute(db, "UPDATE Observations SET committed=-1");
        await CreateAsync(94310); using (var db = SqliteRuntime.Open(paths.DatabaseFor(new(GameRegion.Korea, 94310)), false)) SqliteRuntime.Execute(db, "UPDATE Metadata SET purpose=99");
        var browser = new LedgerBrowser();
        try
        {
            var catalog = await StoredLedgerCatalog.ListAsync(config);
            check(catalog.RootExists && catalog.Scanned == 12 && catalog.Excluded == 3 && !catalog.Truncated && catalog.Items.Length == 9,
                "Saved catalog failed to separate malformed folders, synthetic purpose and individual bad ledgers.");
            check(catalog.Items[0] is { Character.ContentId: 94302, Readable: true, LastCommit: 1, CleanShutdown: true } &&
                catalog.Items.Single(c => c.Character == a) is { Readable: true, LastCommit: 1, CleanShutdown: false },
                "Catalog ordering or committed metadata from open/closed writers was wrong.");
            check(catalog.Items.Count(c => !c.Readable) == 7 && catalog.Items.Where(c => !c.Readable).All(c => c.Error is { Length: <= 512 }),
                "One malformed/future/foreign-owner file aborted discovery or became selectable.");
            check(!File.Exists(absent), "Read-only discovery created a missing database.");
            var afterBytes = await File.ReadAllBytesAsync(bPath);
            check(bytes.SequenceEqual(afterBytes), "Catalog metadata read changed a closed database's bytes.");
            using (var db = SqliteRuntime.Open(bPath, true)) check(SqliteRuntime.Long(db, "SELECT count(*) FROM sqlite_master WHERE name='ix_history_confidence'") == 0,
                "Listing a stored ledger added optional writer indexes.");
            aWriter.TryEnqueue(projection.Project(new(null, 11), DateTimeOffset.UtcNow, 2).Observation!); await aWriter.FlushAsync();
            var updated = await StoredLedgerCatalog.ListAsync(config);
            check(updated.Items.Single(c => c.Character == a).LastCommit == 2 && aWriter.Status.Accepting,
                "Catalog did not read committed updates while the sole writer stayed open.");
            browser.LoadStoredLedgers(config); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Path is null && browser.State.StoredLedgers?.Items.Length == 9,
                "Catalog could not be loaded before opening any source database.");
            var selected = browser.State.StoredLedgers!.Items.First(c => c.Readable);
            browser.Open(selected.Path, selected.Character, LedgerPurpose.Character); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Character == b && browser.State.Purpose == LedgerPurpose.Character &&
                browser.State.Dashboard!.Holdings.Single().Quantity == 20, "Selected catalog identity did not reach the real saved-reader/browser path.");
            browser.Open(paths.DatabaseFor(new(GameRegion.Korea, 94305)), new(GameRegion.Korea, 94305), LedgerPurpose.Character); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.Character == b,
                "A mismatched catalog file bypassed normal reader identity validation.");
            browser.LoadStoredLedgers(config); browser.Open(paths.DatabaseFor(a), a, LedgerPurpose.Character); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Character == a && browser.State.Dashboard!.Holdings.Single().Quantity == 11,
                "Replaced catalog job overwrote the newer selected source.");
            var missing = await StoredLedgerCatalog.ListAsync(Path.Combine(config, "absent-config"));
            check(!missing.RootExists && missing.Scanned == 0 && missing.Items.IsEmpty && !Directory.Exists(Path.Combine(config, "absent-config")),
                "Absent storage discovery created a directory or invented ledger candidates.");
            using var cancel = new CancellationTokenSource(); cancel.Cancel(); var cancelled = false;
            try { await StoredLedgerCatalog.ListAsync(config, cancel.Token); } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled, "Cancelled stored-ledger scan ignored admission cancellation.");
            var limitedConfig = Path.Combine(root, "stored-ledger-limit"); var limitedRoot = Path.Combine(limitedConfig, "ledger", "kr");
            for (ulong id = 1; id <= StoredLedgerCatalog.MaximumDirectories + 1u; id++) Directory.CreateDirectory(Path.Combine(limitedRoot, id.ToString("x16")));
            var limited = await StoredLedgerCatalog.ListAsync(limitedConfig);
            check(limited.Truncated && limited.Scanned == StoredLedgerCatalog.MaximumDirectories && limited.Items.Length == StoredLedgerCatalog.MaximumItems,
                "Stored ledger metadata scan/display bounds were not enforced.");
        }
        finally { await browser.StopAsync(); await aWriter.DisposeAsync(); }
        Console.WriteLine("Read-only stored-character discovery, identity/purpose, active writer, bounds and selected browser passed.");
    }
}
