using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class ArmouryScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9553);
    private static readonly AssetKey Gear = new(AssetNamespace.Item, 4220);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private static ImmutableArray<CharacterBag> Views(int? filled = null) => CharacterArmouryProjector.Containers
        .Select(type => new CharacterBag(type, type == filled ? [new(Gear, 1)] : [default])).ToImmutableArray();
    private static CharacterInventoryFrame Body(bool item) => new(Enumerable.Range(0, 4)
        .Select(type => new CharacterBag(type, type == 0 && item ? [new(Gear, 1)] : [default])).ToImmutableArray(), 0);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = new CharacterArmouryProjector(); p.Begin(session);
        check(p.Project(default, At, 0) is { Observations.IsEmpty: true, Gaps.IsEmpty: true } && p.ObservedContainers == 0,
            "Unavailable armoury invented known-empty domains.");
        var first = p.Project(Views(3500), At, 1);
        check(first.Observations.Length == 12 && first.Gaps.IsEmpty && p.ObservedContainers == 12 &&
            first.Observations.All(o => o.IsValid && o.Updates.Single().IsBaseline && o.Flows.IsEmpty) &&
            first.Observations.Select(o => o.Id).Distinct().Count() == 12, "Armoury baselines duplicate IDs or become acquisition.");
        check(p.Project(Views(3500), At, 2).Observations.IsEmpty, "Unchanged armoury recorded history.");
        var moved = p.Project(Views(3300), At.AddSeconds(1), 3);
        check(moved.Observations.Length == 2 && moved.Observations.All(o => o.Flows.IsEmpty) &&
            moved.Observations.SelectMany(o => o.Updates).SelectMany(u => u.Values).Sum(v => v.After - v.Before) == 0,
            "Physical armoury movement created expense/acquisition.");
        var missing = Views(3300).Where(v => v.Container != 3300).ToImmutableArray();
        var gap = p.Project(missing, At.AddSeconds(2), 4);
        check(gap.Gaps is [{ Container: 3300 }] && gap.Observations.IsEmpty && p.ObservedContainers == 11,
            "One missing armoury container zeroed other domains.");
        check(p.Project(missing, At, 5).Gaps.IsEmpty, "Armoury gap repeated without a new view.");
        var recovered = p.Project(Views(), At.AddSeconds(3), 6);
        check(recovered.Observations is [{ Updates: [{ IsBaseline: true, Epoch: 2, Values.IsEmpty: true }] }],
            "Known-empty armoury recovery invented a zero delta across gap.");
        foreach (var bad in new[] { Views().Add(Views()[0]), ImmutableArray.Create(new CharacterBag(11000, [new(Gear, 1)])),
                     ImmutableArray.Create(new CharacterBag(3500, [])), ImmutableArray.Create(new CharacterBag(3500, [new(Gear, 2)])),
                     ImmutableArray.Create(new CharacterBag(3500, Enumerable.Repeat(new InventoryValue(Gear, 1), 51).ToImmutableArray())) })
        {
            var invalid = false;
            try { p.Project(bad, At, 7); } catch (ArgumentException) { invalid = true; }
            check(invalid && p.Project(Views(), At, 8).Observations.IsEmpty && p.ObservedContainers == 12,
                "Malformed/foreign armoury mutated saved projection state.");
        }
        p.Invalidate();
        var allOld = CharacterArmouryProjector.Containers.Select((type, c) => new CharacterBag(type,
            Enumerable.Range(0, 50).Select(i => new InventoryValue(new(AssetNamespace.Item, (uint)(100 + c * 100 + i)), 1)).ToImmutableArray())).ToImmutableArray();
        var allNew = allOld.Select(v => v with { Slots = v.Slots.Select(s => new InventoryValue(new(AssetNamespace.Item, s.Asset.Id + 10000), 1)).ToImmutableArray() }).ToImmutableArray();
        p.Project(allOld, At, 9);
        var worst = p.Project(allNew, At, 10);
        check(worst.Observations.Length == 12 && worst.Observations.All(o => o.IsValid && o.Updates.Single().Values.Length == 100),
            "Maximum armoury replacement exceeded bounded atomic observation size.");
        var lost = p.Invalidate();
        check(lost.Length == 12 && p.Invalidate().IsEmpty && p.ObservedContainers == 0, "Armoury invalidation omitted domains.");
        var other = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9554)); p.Begin(other);
        var restarted = p.Project(Views(), At, 11);
        check(restarted.Observations[0].Id.Sequence == 1 && restarted.Observations.All(o => o.Id.Session == other.Id &&
            o.Updates.All(u => u.Domain.OwnerId == other.Character.ContentId && u.Epoch == 1 && u.IsBaseline)), "Armoury leaked prior session/character state.");
        await PersistAsync(Path.Combine(root, "armoury"), session, check);
        Console.WriteLine("Armoury physical domains, bounded observations, backup and saved UI checks passed.");
    }

    private static async Task PersistAsync(string root, LedgerSession session, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        var p = new CharacterArmouryProjector(); p.Begin(session);
        var body = new CharacterInventoryProjector(2000); body.Begin(session);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        writer.TryEnqueue(body.Project(Body(true), At, 1).Observation!);
        foreach (var o in p.Project(Views(), At, 1).Observations) { writer.TryEnqueue(o); writer.TryEnqueue(o); }
        writer.TryEnqueue(body.Project(Body(false), At.AddSeconds(1), 2).Observation!);
        foreach (var o in p.Project(Views(3500), At.AddSeconds(1), 2).Observations) writer.TryEnqueue(o);
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var d = await reader.DashboardAsync(All);
        check(d.Holdings.Where(h => h.Asset == Gear).Sum(h => h.Quantity) == 1 && d.Holdings.Single(h => h.Asset == Gear && h.Quantity == 1).Domain.Container == 3500 && d.Totals.IsEmpty,
            "Saved bag-to-armoury movement double counted holdings or flows.");
        var domain = new LedgerDomain("character", Character.ContentId, 3500).ToString();
        var filter = All with { Domain = domain };
        check((await reader.HistoryAsync(filter)).Items.Length == 2, "Armoury retry/domain filter duplicated or lost records.");
        var csvPath = Path.Combine(root, "armoury.csv");
        var csvRows = await LedgerDataManagement.ExportCsvAsync(reader, filter, csvPath);
        check(csvRows == 2 && (await File.ReadAllTextAsync(csvPath)).Contains(domain, StringComparison.Ordinal), "Armoury filtered CSV lost original domain.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        var manifest = await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Character);
        var backupReader = new LedgerReader(Path.Combine(backup.Directory, "ledger.db"), Character, LedgerPurpose.Character);
        check(manifest.LastCommit == writer.Status.LastCommit && (await backupReader.DashboardAsync(All)).Holdings.Single(h => h.Asset == Gear && h.Quantity == 1).Domain.Container == 3500,
            "Validated backup lost new physical domain holdings.");
        var gaps = p.Project(Views(3500).Where(v => v.Container != 3500).ToImmutableArray(), At.AddSeconds(2), 3).Gaps;
        writer.ReportGap(session, gaps, "offline armoury domain unavailable"); await writer.FlushAsync();
        check(LedgerViews.Holdings(await reader.DashboardAsync(All)).Single(h => h.Asset == Gear).KnownQuantity == 0,
            "Gapped armoury last value was counted in confirmed location sum.");
        foreach (var o in p.Project(Views(3500), At.AddSeconds(3), 4).Observations) writer.TryEnqueue(o);
        await writer.FlushAsync();
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        try
        {
            check(browser.State.Error is null && browser.State.Dashboard!.Holdings.Any(h => h.Domain.Container == 3500 && h.Quantity == 1),
                "Saved armoury did not reach actual screen browser DTOs.");
            browser.Refresh(filter, false); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Rows.Length == 4, "Related armoury history lost gap/rebaseline records.");
        }
        finally { await browser.StopAsync(); }
        await writer.DisposeAsync();
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        var rollback = false;
        try { await LedgerDataManagement.RestoreForChecksAsync(reader, preview, () => throw new IOException("offline armoury reopen failure")); }
        catch (IOException) { rollback = true; }
        check(rollback && (await reader.HistoryAsync(All)).Fence == preview.CurrentCommit,
            "Restore failure did not retain original armoury history.");
        var restored = await LedgerDataManagement.RestoreClosedAsync(reader, preview);
        check(File.Exists(restored.PreservedOriginal) && (await reader.HistoryAsync(All)).Fence == backup.Manifest.LastCommit &&
            (await reader.DashboardAsync(All)).Holdings.Any(h => h.Domain.Container == 3500 && h.Quantity == 1),
            "Restored armoury lost original preservation or validated holdings.");
    }
}
