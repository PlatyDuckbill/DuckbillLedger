using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class KeyItemScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9557);
    private static readonly AssetKey Event = new(AssetNamespace.EventItem, 2000001);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private static CharacterBag View(params InventoryValue[] slots) => new(2004, slots.ToImmutableArray());

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = new CharacterKeyItemsProjector(); p.Begin(session);
        check(p.Project(null, At, 0).Observation is null && p.NeedsView, "Missing key-item view invented zero.");
        var first = p.Project(View(new InventoryValue(Event, 3), default), At, 1).Observation!;
        check(first.IsValid && first.Updates is [{ IsBaseline: true, Epoch: 1 }] && first.Flows.IsEmpty && !p.NeedsView,
            "Key-item starting quantity became acquisition or wrong epoch.");
        check(p.Project(View(default, new InventoryValue(Event, 1), new InventoryValue(Event, 2)), At, 2).Observation is null,
            "Key-item slot reorder/split invented a change.");
        var change = p.Project(View(new InventoryValue(Event, 1)), At.AddSeconds(1), 3).Observation!;
        check(change.Updates[0].Values is [{ Before: 3, After: 1, Asset.Namespace: AssetNamespace.EventItem }] && change.Flows.IsEmpty,
            "Key-item quantity loss inferred quest/use expense or lost namespace.");
        var gap = p.Project(null, At.AddSeconds(2), 4);
        check(gap.Gaps is [{ Container: 2004 }] && p.Project(null, At, 5).Gaps.IsEmpty, "Key-item gap repeated or omitted.");
        var back = p.Project(View(default(InventoryValue)), At.AddSeconds(3), 6).Observation!;
        check(back.Updates is [{ IsBaseline: true, Epoch: 2, Values.IsEmpty: true }] && back.Flows.IsEmpty,
            "Empty key-item recovery treated missing interval as confirmed loss.");
        foreach (var bad in new[] { new CharacterBag(2003, [new(Event, 1)]), View(),
                     View(new InventoryValue(new(AssetNamespace.Item, Event.Id), 1)), View(new InventoryValue(Event, 0)),
                     View(new InventoryValue(new(AssetNamespace.EventItem, Event.Id, true), 1)),
                     View(Enumerable.Repeat(default(InventoryValue), 257).ToArray()) })
        {
            var invalid = false;
            try { p.Project(bad, At, 7); } catch (ArgumentException) { invalid = true; }
            check(invalid && p.Project(View(default(InventoryValue)), At, 8).Observation is null, "Malformed/foreign key-item view mutated baseline.");
        }
        var old = Enumerable.Range(0, 256).Select(i => new InventoryValue(new(AssetNamespace.EventItem, (uint)(2000100 + i)), 1)).ToArray();
        var newer = old.Select(v => new InventoryValue(new(AssetNamespace.EventItem, v.Asset.Id + 1000), 1)).ToArray();
        p.Project(View(old), At, 9);
        var max = p.Project(View(newer), At, 10).Observation!;
        check(max.IsValid && max.Updates[0].Values.Length == 512, "Maximum key-item replacement exceeded bounded payload.");
        check(p.Invalidate().Length == 1 && p.Invalidate().IsEmpty, "Key-item invalidation omitted/repeated domain.");
        var other = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9558)); p.Begin(other);
        var reset = p.Project(View(new InventoryValue(Event, 1)), At, 11).Observation!;
        check(reset.Id.Sequence == 1 && reset.Id.Session == other.Id && reset.Updates is [{ IsBaseline: true, Epoch: 1, Domain.OwnerId: 9558 }],
            "Key-item state leaked across sessions/characters.");
        await PersistAsync(Path.Combine(root, "key-items"), session, check);
        Console.WriteLine("Key-item namespace, bounded projection, saved UI/CSV and backup checks passed.");
    }

    private static async Task PersistAsync(string root, LedgerSession session, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var p = new CharacterKeyItemsProjector(); p.Begin(session);
        var first = p.Project(View(new InventoryValue(Event, 3)), At, 1).Observation!;
        writer.TryEnqueue(first); writer.TryEnqueue(first);
        writer.TryEnqueue(p.Project(View(new InventoryValue(Event, 1)), At.AddSeconds(1), 2).Observation!);
        var normal = new AssetKey(AssetNamespace.Item, Event.Id);
        var body = new CharacterInventoryProjector(2000); body.Begin(session);
        writer.TryEnqueue(body.Project(new(Enumerable.Range(0, 4).Select(i => new CharacterBag(i, i == 0 ? [new(normal, 9)] : [default])).ToImmutableArray(), 7), At, 1).Observation!);
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var d = await reader.DashboardAsync(All);
        check(d.Holdings.Single(h => h.Asset == Event).Quantity == 1 && d.Holdings.Single(h => h.Asset == normal).Quantity == 9 && d.Totals.IsEmpty,
            "Saved key-item namespace collided with normal item or became confirmed expense.");
        var domain = new LedgerDomain("character", Character.ContentId, 2004).ToString();
        var filter = All with { Domain = domain };
        check((await reader.HistoryAsync(filter)).Items.Length == 2, "Key-item retry/domain filter duplicated or lost records.");
        var csvPath = Path.Combine(root, "key-items.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, filter, csvPath) == 2 && (await File.ReadAllTextAsync(csvPath)).Contains(LedgerKeys.Asset(Event), StringComparison.Ordinal),
            "Key-item CSV lost EventItem identity.");
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        try { check(browser.State.Error is null && browser.State.AssetTotals.Single(h => h.Asset == Event).KnownQuantity == 1,
            "Saved EventItem did not reach actual screen browser DTOs."); }
        finally { await browser.StopAsync(); }
        writer.ReportGap(session, p.Project(null, At.AddSeconds(2), 3).Gaps, "offline key-item unavailable"); await writer.FlushAsync();
        check(LedgerViews.Holdings(await reader.DashboardAsync(All)).Single(h => h.Asset == Event).KnownQuantity is null,
            "Key-item gap counted old last value as known.");
        writer.TryEnqueue(p.Project(View(default(InventoryValue)), At.AddSeconds(3), 4).Observation!); await writer.FlushAsync();
        check(!(await reader.DashboardAsync(All)).Holdings.Any(h => h.Asset == Event) && (await reader.DashboardAsync(All)).Holdings.Single(h => h.Asset == normal).Quantity == 9,
            "Key-item empty baseline failed to clear old value or erased another domain.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Character)).LastCommit == writer.Status.LastCommit,
            "Key-item backup validation lost consistent fence.");
    }
}
