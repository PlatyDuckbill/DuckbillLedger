using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>The retainer file beside the ledger: saved, read again, damaged, and never part of the money records.</summary>
internal static class RetainerFileScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "retainers", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 71)); var path = Path.Combine(folder, "ledger.db"); var at = DateTimeOffset.UtcNow;
        var file = RetainerBookFile.PathFor(path); var potion = new AssetKey(AssetNamespace.Item, 4551, true); var rated = new AssetKey(AssetNamespace.Item, 5000, false, true, 412);
        ImmutableArray<RetainerItem> items = [new(RetainerPart.Bag, potion, 12), new(RetainerPart.Bag, rated, 1), new(RetainerPart.Equipped, new(AssetNamespace.Item, 1700), 1)];
        RetainerReading Seen(long gil) => new([new(ulong.MaxValue, "시험 집사", gil, true)], new(ulong.MaxValue, true, true, gil, items));
        var errors = 0;

        check(RetainerBookFile.Read(path) == RetainerBook.Empty && !File.Exists(file), "A missing retainer file is not an empty state.");
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character)) await writer.FlushAsync();
        var before = File.ReadAllBytes(path);
        var keeper = new RetainerKeeper(_ => errors++); check(keeper.Current is null, "Retainers were known before a ledger was open.");
        keeper.Open(path); keeper.Observe(path, Seen(1), at); await keeper.Pending; keeper.Observe(path, Seen(5000), at); keeper.Observe(path, Seen(5000), at); keeper.Observe(path, Seen(5000), at); await keeper.Pending;
        check(keeper.Current is { Book.Gil: 5000 } && RetainerBookFile.Read(path) is { IsValid: true, Gil: 5000 } saved && saved.Retainers[0].Items.SequenceEqual(items) && saved.Retainers[0] is { Name: "시험 집사", Id: ulong.MaxValue } && saved.Retainers[0].GilAt == at, "The saved retainer differs from what was seen.");
        check(File.ReadAllBytes(path).AsSpan().SequenceEqual(before) && !File.Exists(file + ".tmp"), "Saving a retainer changed the ledger or left a partial file.");

        // The next start, and another character in between.
        var other = Path.Combine(folder, "other", "ledger.db"); Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        var again = new RetainerKeeper(_ => errors++); again.Open(path); await again.Pending; check(again.Current is { Book.Gil: 5000 }, "The retainers were gone after a restart.");
        for (var i = 0; i < 3; i++) again.Observe(path, Seen(6000), at); again.Open(other); again.Observe(path, Seen(9), at); await again.Pending;
        check(again.Current is { Book.Retainers.IsEmpty: true } && !File.Exists(RetainerBookFile.PathFor(other)), "Another character got the retainers of the first.");
        again.Open(path); await again.Pending; check(again.Current is { Book.Gil: 6000 }, "A save that was still waiting was lost when the character changed.");

        // The browser reads what is beside the ledger file it shows, and money totals stay the character's own.
        var browser = new LedgerBrowser(reportError: _ => errors++); browser.Open(path, session.Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State is { Error: null, Retainers.Gil: 6000, MoneyFlow: { LastBalance: null } money } && money.Income(true) == 0 && browser.State.AssetTotals.IsEmpty && browser.State.Activities.IsEmpty, "Retainers became money records, or were not loaded.");
        var backup = Path.Combine(folder, "backup", "ledger.db"); Directory.CreateDirectory(Path.GetDirectoryName(backup)!); File.Copy(path, backup);
        browser.Open(backup, session.Character, LedgerPurpose.Character); await browser.PendingOperation; check(browser.State is { Error: null, Retainers.Retainers.IsEmpty: true }, "A copy in another folder shows today's retainers.");
        check(errors == 0, "A normal retainer file was reported as an error.");

        // A damaged or unknown file never stops the ledger and is not thrown away.
        foreach (var bad in new[] { "{", "null", "{\"Version\":2,\"Retainers\":[]}", "{\"Version\":1,\"Retainers\":[{\"Id\":\"x\"}]}", "{\"Version\":1,\"Retainers\":[{\"Id\":\"1\",\"Name\":\"a\",\"Gil\":-5,\"Items\":[]}]}" })
        {
            File.WriteAllText(file, bad); errors = 0; var threw = false; try { RetainerBookFile.Read(path); } catch (InvalidDataException) { threw = true; }
            browser.Open(path, session.Character, LedgerPurpose.Character); await browser.PendingOperation;
            var next = new RetainerKeeper(_ => errors++); next.Open(path); await next.Pending;
            check(threw && browser.State is { Error: null, Dashboard: not null, Retainers.Retainers.IsEmpty: true } && errors == 2 && File.ReadAllText(file) == bad, "A damaged retainer file was hidden, or stopped the ledger: " + bad);
            next.Observe(path, Seen(70), at); next.Observe(path, Seen(70), at); await next.Pending;
            check(RetainerBookFile.Read(path).Gil == 70 && File.ReadAllText(file + ".unreadable") == bad, "The damaged file was not kept: " + bad);
        }
    }
}
