using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>The Bozja file beside the ledger: saved, read again, damaged, and never part of the records.</summary>
internal static class BozjaFileScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "bozja", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder); var path = Path.Combine(folder, "ledger.db"); var file = BozjaNotesFile.PathFor(path); var at = DateTimeOffset.UtcNow; var errors = 0;
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 72)); await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character)) await writer.FlushAsync(); var before = File.ReadAllBytes(path);
        static BozjaReading Seen(uint mettle, int count) => new(mettle, 900, [new(20701, count)], [new(20702, 2)]);
        check(BozjaNotesFile.Read(path) == BozjaNotes.Empty && !File.Exists(file), "A missing Bozja file is not an empty state.");
        var keeper = new BozjaKeeper(_ => errors++); check(keeper.Current is null, "Bozja was known before a ledger was open."); keeper.Open(path); await keeper.Pending;
        keeper.Observe(path, Seen(40, 1), at); keeper.Observe(path, Seen(40, 1), at); keeper.Observe(path, Seen(50, 3), at); keeper.Observe(path, Seen(50, 3), at); await keeper.Pending;
        check(BozjaNotesFile.Read(path) is { IsValid: true, Mettle: 50, Needed: 900 } saved && saved.Stored.SequenceEqual([new(20701, 3)]) && saved.Carried.SequenceEqual([new(20702, 2)]) && saved.FindsAt == at && !File.Exists(file + ".tmp") && File.ReadAllBytes(path).AsSpan().SequenceEqual(before), "Bozja was not saved whole, or the ledger changed.");
        // Another character in between, and a save that was still waiting.
        var other = Path.Combine(folder, "other", "ledger.db"); Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        keeper.Observe(path, Seen(60, 4), at); keeper.Observe(path, Seen(60, 4), at); await keeper.Pending; keeper.Open(other); keeper.Observe(path, Seen(1, 1), at); await keeper.Pending;
        check(keeper.Current is { } empty && empty.Notes == BozjaNotes.Empty && !File.Exists(BozjaNotesFile.PathFor(other)), "Another character got the Bozja state of the first.");
        keeper.Open(path); await keeper.Pending; check(keeper.Current is { Notes: { Mettle: 60 } again } && again.Stored[0].Count == 4, "The saved state was gone after another character.");
        var browser = new LedgerBrowser(reportError: _ => errors++); browser.Open(path, session.Character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State is { Error: null, Bozja.Mettle: 60 } && browser.State.AssetTotals.IsEmpty && browser.State.Activities.IsEmpty && errors == 0, "Bozja became a record or is not shown."); await browser.StopAsync();
        // The file of the build before had one list for both places.
        File.WriteAllText(file, """{"Version":1,"Mettle":77,"Needed":900,"MettleAt":"2027-01-01T00:00:00+00:00","Finds":[{"Action":20701,"Stored":3,"Carried":2}],"FindsAt":"2027-01-01T00:00:00+00:00"}"""); check(BozjaNotesFile.Read(path) is { IsValid: true, Mettle: 77, FindsAt: null }, "The mettle of the build before is lost.");
        // A damaged file is told and kept, and recording goes on.
        foreach (var bad in new[] { "{", "{}", "null", """{"Version":1,"Mettle":5,"Needed":1,"MettleAt":null,"Finds":[],"FindsAt":null}""", """{"Version":2,"Mettle":null,"Needed":0,"MettleAt":null,"Stored":[null],"StoredAt":null,"Carried":[],"CarriedAt":null}""", """{"Version":2,"Needed":0}""", """{"Version":3,"Needed":0,"Stored":[],"Carried":[]}""" })
        {
            File.WriteAllText(file, bad); var failed = 0; var broken = new BozjaKeeper(_ => failed++); broken.Open(path); await broken.Pending; broken.Observe(path, Seen(7, 1), at); broken.Observe(path, Seen(7, 1), at); await broken.Pending;
            check(failed == 1 && BozjaNotesFile.Read(path).Mettle == 7 && File.ReadAllText(file + ".unreadable") == bad, "A damaged Bozja file was lost or stopped the reading: " + bad);
        }
    }
}
