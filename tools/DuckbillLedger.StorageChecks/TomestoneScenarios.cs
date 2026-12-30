using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class TomestoneScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var rows = ImmutableArray.Create(new TomestoneSheetRow(28, 1, 6), new(47, 4, 10), new(48, 2, 7), new(49, 3, 5));
        var selected = TomestoneReadback.Select(rows);
        check(selected.Count == 4 && selected[47] == 10 && selected[48] == 7 && selected[49] == 5,
            "Known sheet tomestones lost their individual physical slots.");
        check(CharacterCurrencyContracts.All.Select(c => c.ItemId).ToHashSet().SetEquals([20u,21u,22u,25u,27u,28u,29u,47u,48u,49u]),
            "Registered wallet IDs drifted or unsupported currencies were inferred.");
        check(TomestoneReadback.Select(default).IsEmpty && TomestoneReadback.Select([]).IsEmpty &&
            TomestoneReadback.Select(Enumerable.Repeat(rows[0], TomestoneReadback.MaximumRows + 1).ToImmutableArray()).IsEmpty,
            "Absent/oversized tomestone metadata became valid contracts.");
        check(!TomestoneReadback.Select(rows.Add(new(47, 4, 11))).ContainsKey(47) && TomestoneReadback.Select(rows.Add(new(47, 4, 11))).Count == 3,
            "Duplicate item metadata was silently selected or disabled unrelated wallets.");
        check(!TomestoneReadback.Select(rows.Add(new(999, 2, 5))).ContainsKey(49), "A conflicting physical slot was accepted.");
        foreach (var bad in new[] { new TomestoneSheetRow(49, 0, 5), new(49, 5, 5), new(49, 3, -1), new(49, 3, 1000), new(999, 3, 5) })
            check(TomestoneReadback.Select([bad]).IsEmpty, "Invalid/unsupported tomestone relationship passed metadata admission.");
        var supported = CharacterCurrencyContracts.All.Select(c => c.ItemId).ToImmutableHashSet();
        var zero = new CurrencyReadback(49, 0, 2000, 5, 5, false, 0, 0, selected[49]);
        check(CurrencyReadbackAdmission.Select([zero], supported, 2000).Single().Quantity == 0,
            "Matching physical tomestone zero became missing or income.");
        foreach (var bad in new[] { zero with { ExpectedSlot = null }, zero with { ExpectedSlot = 7 }, zero with { ReadIndex = 7 },
            zero with { NamedAmount = null }, zero with { NamedAmount = 1 }, zero with { Symbolic = true }, zero with { Flags = 1 } })
            check(CurrencyReadbackAdmission.Select([bad], supported, 2000).IsEmpty, "Unproven physical tomestone row was recorded.");
        check(CurrencyReadbackAdmission.Select([zero, zero], supported, 2000).IsEmpty &&
            CurrencyReadbackAdmission.Select([new(29, 0, 2000, 1, 1, false, 0, 0)], supported, 2000).Single().Asset.Id == 29,
            "Duplicate tomestone or legacy named wallet admission regressed.");

        var character = new CharacterKey(GameRegion.Korea, 9560);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var path = Path.Combine(root, "tomestones", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var projector = new CharacterCurrencyProjector(); projector.Begin(session);
        ImmutableArray<DuckbillLedger.Core.Inventory.InventoryValue> Values(long a, long b, long c) =>
            [new(new(AssetNamespace.Item, 47), a), new(new(AssetNamespace.Item, 48), b), new(new(AssetNamespace.Item, 49), c)];
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var first = projector.Project(Values(100, 50, 0), at, 1);
        foreach (var o in first.Observations) { writer.TryEnqueue(o); writer.TryEnqueue(o); }
        foreach (var o in projector.Project(Values(90, 60, 0), at.AddSeconds(1), 2).Observations) writer.TryEnqueue(o);
        await writer.FlushAsync();
        var reader = new LedgerReader(path, character, LedgerPurpose.Character);
        var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
        var dashboard = await reader.DashboardAsync(all);
        check(dashboard.Holdings.Length == 3 && dashboard.Totals.IsEmpty && dashboard.UnconfirmedFlows == 2 &&
            (await reader.HistoryAsync(all)).Items.Length == 5 && dashboard.Holdings.Single(h => h.Asset.Id == 49).Quantity == 0,
            "Tomestone storage lost zero, duplicated retries or promoted unknown net changes.");
        var browser = new LedgerBrowser(includeCaptureScope: true); browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        try
        {
            check(browser.State.Error is null && browser.State.AssetTotals.Single(a => a.Asset.Id == 48).KnownQuantity == 60 &&
                browser.State.CaptureScope is { Supported: 32, LastKnown: 3, NeverObserved: 29 },
                "New tomestones did not reach the actual saved browser/scope path.");
            browser.Refresh(all with { ItemId = 49 }, false); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Rows.Length == 1 && browser.State.AssetTotals.Single().KnownQuantity == 0,
                "Tomestone related history lost its known-zero baseline.");
        }
        finally { await browser.StopAsync(); }
        var csv = Path.Combine(root, "tomestones", "zero.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, all with { ItemId = 49 }, csv) == 1 && File.Exists(csv),
            "New wallet filtered CSV did not preserve the baseline.");
        var missing = projector.Project([new(new(AssetNamespace.Item, 47), 90)], at.AddSeconds(2), 3);
        writer.ReportGap(session, missing.Gaps, "offline tomestone rows missing"); await writer.FlushAsync();
        dashboard = await reader.DashboardAsync(all);
        check(LedgerViews.Holdings(dashboard).Single(a => a.Asset.Id == 48).KnownQuantity is null &&
            LedgerViews.Holdings(dashboard).Single(a => a.Asset.Id == 47).KnownQuantity == 90,
            "Missing tomestone became zero or invalidated a different wallet.");
        foreach (var o in projector.Project(Values(90, 0, 0), at.AddSeconds(3), 4).Observations) writer.TryEnqueue(o);
        await writer.FlushAsync();
        dashboard = await reader.DashboardAsync(all);
        check(dashboard.Totals.IsEmpty && dashboard.UnconfirmedFlows == 2 && dashboard.Holdings.Single(h => h.Asset.Id == 48).Quantity == 0,
            "Tomestone gap recovery invented income/expense instead of a new baseline.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "tomestones", "backup"));
        await LedgerDataManagement.ValidateBackupAsync(backup.Directory, character, LedgerPurpose.Character);
        var saved = await new LedgerReader(Path.Combine(backup.Directory, "ledger.db"), character, LedgerPurpose.Character).DashboardAsync(all);
        check(saved.Holdings.Single(h => h.Asset.Id == 47).Quantity == 90 && saved.Holdings.Single(h => h.Asset.Id == 48).Quantity == 0,
            "Consistent backup omitted the newly registered wallets.");
        Console.WriteLine("Known tomestone sheet/physical slot admission, saved browser, zero/gap and export/backup passed.");
    }
}

