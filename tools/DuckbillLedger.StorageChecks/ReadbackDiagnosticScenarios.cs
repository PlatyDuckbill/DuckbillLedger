using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core.Capture;

internal static class ReadbackDiagnosticScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var supported = CharacterCurrencyContracts.All.Select(c => c.ItemId).ToHashSet();
        var valid = new CurrencyReadback(20, 0, 2000, 0, 0, false, 0, 0);
        var cases = new (string Name, CurrencyReadback Row, ReadbackIssue Expected)[]
        {
            ("known zero", valid, ReadbackIssue.Accepted),
            ("symbolic", valid with { Symbolic = true }, ReadbackIssue.SymbolicRow),
            ("container", valid with { Container = 10000 }, ReadbackIssue.InvalidLayout),
            ("slot", valid with { Slot = 1 }, ReadbackIssue.InvalidLayout),
            ("index", valid with { Slot = -1, ReadIndex = -1 }, ReadbackIssue.InvalidLayout),
            ("negative", valid with { Quantity = -1 }, ReadbackIssue.InvalidQuantity),
            ("flags", valid with { Flags = 1 }, ReadbackIssue.InvalidFlags),
            ("getter absent", valid with { NamedAmount = null }, ReadbackIssue.GetterUnavailable),
            ("getter mismatch", valid with { Quantity = 1 }, ReadbackIssue.GetterMismatch),
        };
        foreach (var test in cases)
        {
            var report = CurrencyReadbackAdmission.Inspect([test.Row], supported, 2000);
            check(report.Wallets.Single(w => w.ItemId == 20).Issue == test.Expected &&
                report.Values.Length == (test.Expected == ReadbackIssue.Accepted ? 1 : 0), test.Name + ": reason and actual admission disagreed.");
        }
        var missing = CurrencyReadbackAdmission.Inspect([], supported, 2000);
        check(missing.Values.IsEmpty && missing.Wallets.All(w => w.Issue == ReadbackIssue.MissingPhysicalRow), "Missing physical currency became a known zero.");
        var unloaded = CurrencyReadbackAdmission.Inspect(default, supported, 2000, ReadbackIssue.NotLoaded);
        check(unloaded.Values.IsDefault && unloaded.Wallets.Length == 10 && unloaded.Wallets.All(w => w.Issue == ReadbackIssue.NotLoaded),
            "Unloaded container lost unknown semantics or precise bounded status.");
        var duplicate = CurrencyReadbackAdmission.Inspect([valid, valid], supported, 2000);
        check(duplicate.Values.IsEmpty && duplicate.Wallets.Single(w => w.ItemId == 20).Issue == ReadbackIssue.DuplicatePhysicalRow,
            "Diagnostic duplicate handling weakened physical admission.");
        var referenceAndPhysical = CurrencyReadbackAdmission.Inspect([valid with { Symbolic = true }, valid], supported, 2000);
        check(referenceAndPhysical.Values.Single().Quantity == 0 && referenceAndPhysical.Wallets.Single(w => w.ItemId == 20).Issue == ReadbackIssue.Accepted,
            "Symbolic references changed the previous physical-only duplicate rule.");
        var tome = valid with { ItemId = 28, Slot = 6, ReadIndex = 6, ExpectedSlot = 7 };
        check(CurrencyReadbackAdmission.Inspect([tome], supported, 2000).Wallets.Single(w => w.ItemId == 28).Issue == ReadbackIssue.SheetSlotMismatch &&
            CurrencyReadbackAdmission.Select([tome with { ExpectedSlot = 6 }], supported, 2000).Length == 1,
            "Tomestone sheet slot proof changed while exposing reasons.");
        var partial = CurrencyReadbackAdmission.Inspect([valid, valid with { ItemId = 21, Quantity = 1, NamedAmount = 2 }], supported, 2000);
        check(partial.Values.Single().Asset.Id == 20 && partial.Values.Single().Quantity == 0 && partial.Wallets.Single(w => w.ItemId == 21).Issue == ReadbackIssue.GetterMismatch,
            "One wallet failure erased a valid zero or contaminated another wallet.");
        var contracts = CurrencyReadbackAdmission.Inspect([valid], new HashSet<uint> { 20 }, 2000);
        check(contracts.Wallets.Count(w => w.Issue == ReadbackIssue.ContractUnavailable) == 9 && contracts.Values.Length == 1,
            "Unvalidated static contracts were reported as physically missing or admitted.");
        check(KeyItemReadbackAdmission.Physical(false, 2004, 2004, 0, 0, 0, 0, 0) == ReadbackIssue.Accepted &&
            KeyItemReadbackAdmission.Physical(false, 2004, 2004, 0, 0, 2, 0, 2000021) == ReadbackIssue.Accepted,
            "Valid empty/physical key-item rows stopped admission.");
        check(KeyItemReadbackAdmission.Physical(true, 2004, 2004, 0, 0, 1, 0, 2000021) == ReadbackIssue.SymbolicRow &&
            KeyItemReadbackAdmission.Physical(false, 0, 2004, 0, 0, 1, 0, 2000021) == ReadbackIssue.InvalidLayout &&
            KeyItemReadbackAdmission.Physical(false, 2004, 2004, -1, -1, 1, 0, 2000021) == ReadbackIssue.InvalidLayout,
            "Key-item symbolic/layout diagnostics relaxed physical guards.");
        check(KeyItemReadbackAdmission.Physical(false, 2004, 2004, 0, 0, -1, 0, 2000021) == ReadbackIssue.InvalidQuantity &&
            KeyItemReadbackAdmission.Physical(false, 2004, 2004, 0, 0, 0, 0, 2000021) == ReadbackIssue.InvalidQuantity &&
            KeyItemReadbackAdmission.Physical(false, 2004, 2004, 0, 0, 1, 0, 0) == ReadbackIssue.InvalidQuantity &&
            KeyItemReadbackAdmission.Physical(false, 2004, 2004, 0, 0, 1, 1, 2000021) == ReadbackIssue.InvalidFlags,
            "Key-item quantity/flag diagnostics changed accepted physical values.");
        check(KeyItemReadbackAdmission.Identity(true, 2000021) == ReadbackIssue.Accepted &&
            KeyItemReadbackAdmission.Identity(false, 4220) == ReadbackIssue.ItemNamespaceMismatch &&
            KeyItemReadbackAdmission.Identity(true, 0) == ReadbackIssue.ItemNamespaceMismatch,
            "Key-item EventItem namespace proof was bypassed by diagnostics.");
        try { CurrencyReadbackAdmission.Inspect(default, supported, 2000, ReadbackIssue.Accepted); check(false, "Default currency rows reported successful readback."); }
        catch (ArgumentException) { check(true, "Default rows fail closed."); }
        var saturated = Enumerable.Repeat(valid, 1000).ToImmutableArray();
        var timer = Stopwatch.StartNew(); var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) CurrencyReadbackAdmission.Inspect(saturated, supported, 2000);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await File.WriteAllTextAsync(Path.Combine(root, "readback-diagnostic-benchmark.json"), JsonSerializer.Serialize(new
        { Rows = 1000, RegisteredWallets = 10, Runs = 100, TotalMs = timer.Elapsed.TotalMilliseconds, AllocatedBytes = allocated,
            Scope = "Managed synthetic admission only; no game callback or SDK read costs" }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Bounded currency/key-item readback reasons preserve unknown/zero and physical admission guards.");
    }
}
