using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CurrencyScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9555);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private static ImmutableArray<InventoryValue> Values(long seals = 100, long mgp = 0) => CharacterCurrencyContracts.All
        .Select(c => new InventoryValue(new(AssetNamespace.Item, c.ItemId), c.ItemId == 20 ? seals : c.ItemId == 29 ? mgp : 0)).ToImmutableArray();

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        Admission(check);
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = new CharacterCurrencyProjector(); p.Begin(session);
        check(p.Project(default, At, 0) is { Observations.IsEmpty: true, Gaps.IsEmpty: true } && p.ObservedWallets == 0,
            "Unloaded currency view invented zero wallets.");
        var first = p.Project(Values(), At, 1);
        check(first.Observations.Length == 10 && p.ObservedWallets == 10 && first.Observations.All(o => o.IsValid && o.Flows.IsEmpty &&
            o.Updates is [{ IsBaseline: true, Values: [{ IsCurrency: true }] }]), "Supported currency baseline became income or lost zero.");
        check(first.Observations.Select(o => o.Id).Distinct().Count() == 10 &&
            first.Observations.All(o => o.Updates[0].Domain.OwnerId == Character.ContentId && o.Updates[0].Domain.Container != 2000),
            "Currency observation IDs collide or logical wallets overwrite legacy gil.");
        check(p.Project(Values(), At, 2).Observations.IsEmpty, "Unchanged wallet recorded duplicate quantity.");
        var change = p.Project(Values(75, 10), At.AddSeconds(1), 3);
        check(change.Observations.Length == 2 && change.Observations.All(o => o.Flows is [{ Kind: FlowKind.Unknown, Confidence: Confidence.Unclassified }]) &&
            change.Observations.SelectMany(o => o.Flows).Any(f => f is { Asset.Id: 20, Quantity: 25, IsOutflow: true }) &&
            change.Observations.SelectMany(o => o.Flows).Any(f => f is { Asset.Id: 29, Quantity: 10, IsOutflow: false }),
            "Currency direction/quantity lost or cause inferred from net change.");
        var partial = p.Project([new(new(AssetNamespace.Item, 20), 75)], At.AddSeconds(2), 4);
        check(partial.Gaps.Length == 9 && partial.Observations.IsEmpty && p.ObservedWallets == 1 &&
            partial.Gaps.All(d => d.Container != CharacterCurrencyProjector.WalletContainer(20)), "Partial wallet failure invalidated known seals or became zero.");
        check(p.Project([new(new(AssetNamespace.Item, 20), 75)], At, 5).Gaps.IsEmpty, "Currency gap repeated.");
        var back = p.Project(Values(75, 500), At.AddSeconds(3), 6);
        check(back.Observations.Length == 9 && back.Observations.All(o => o.Flows.IsEmpty && o.Updates is [{ IsBaseline: true, Epoch: 2 }]),
            "Unknown currency interval became received income.");
        foreach (var bad in new[] { ImmutableArray.Create(new InventoryValue(new(AssetNamespace.Item, 1), 1)),
                     ImmutableArray.Create(new InventoryValue(new(AssetNamespace.Item, 20, true), 1)),
                     ImmutableArray.Create(new InventoryValue(new(AssetNamespace.EventItem, 20), 1)),
                     ImmutableArray.Create(new InventoryValue(new(AssetNamespace.Item, 20), -1)), Values().Add(Values()[0]) })
        {
            var invalid = false;
            try { p.Project(bad, At, 7); } catch (ArgumentException) { invalid = true; }
            check(invalid && p.Project(Values(75, 500), At, 8).Observations.IsEmpty, "Malformed currency copy changed projector state.");
        }
        check(p.Invalidate().Length == 10 && p.Invalidate().IsEmpty && p.ObservedWallets == 0, "Currency invalidation omitted wallets.");
        var other = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9556)); p.Begin(other);
        var reset = p.Project(Values(), At, 9);
        check(reset.Observations[0].Id.Sequence == 1 && reset.Observations.All(o => o.Id.Session == other.Id &&
            o.Updates[0] is { IsBaseline: true, Epoch: 1 } && o.Updates[0].Domain.OwnerId == other.Character.ContentId), "Currency state leaked across characters/session.");
        check(!CharacterCurrencyProjector.TryWallet(2000, out _) && !CharacterCurrencyProjector.TryWallet(1_000_999, out _) &&
            CharacterCurrencyProjector.TryWallet(CharacterCurrencyProjector.WalletContainer(29), out var id) && id == 29,
            "Logical wallet identity overlaps physical/unsupported containers.");
        await PersistAsync(Path.Combine(root, "currencies"), session, check);
        Console.WriteLine("Supported currency readback, isolated wallets, unknown flows and saved UI checks passed.");
    }

    private static void Admission(Action<bool, string> check)
    {
        var supported = CharacterCurrencyContracts.All.Select(c => c.ItemId).ToImmutableHashSet();
        var zero = new CurrencyReadback(20, 0, 2000, 3, 3, false, 0, 0);
        check(CurrencyReadbackAdmission.Select(default, supported, 2000).IsDefault &&
            CurrencyReadbackAdmission.Select([], supported, 2000).IsEmpty, "Missing physical rows became zero currencies.");
        check(CurrencyReadbackAdmission.Select([zero], supported, 2000) is [{ Quantity: 0, Asset.Id: 20 }], "Cross-checked physical zero was discarded.");
        foreach (var row in new[] { zero with { NamedAmount = null }, zero with { NamedAmount = 1 }, zero with { Container = 12000 },
                     zero with { Slot = 4 }, zero with { Symbolic = true }, zero with { Flags = 1 }, zero with { Quantity = -1 },
                     zero with { ReadIndex = -1, Slot = -1 }, zero with { ItemId = 1 } })
            check(CurrencyReadbackAdmission.Select([row], supported, 2000).IsEmpty, "Unavailable, symbolic, wrong-owner/slot/quality or mismatched row established a wallet.");
        check(CurrencyReadbackAdmission.Select([zero, zero, new(25, 2, 2000, 4, 4, false, 0, 2)], supported, 2000) is [{ Asset.Id: 25, Quantity: 2 }],
            "Duplicate currency row retained ambiguous quantity or damaged another wallet.");
        check(CurrencyReadbackAdmission.Select([zero], ImmutableHashSet<uint>.Empty, 2000).IsEmpty, "Unvalidated static currency contract was admitted.");
        var excessive = false;
        try { CurrencyReadbackAdmission.Select(Enumerable.Repeat(zero, 1001).ToImmutableArray(), supported, 2000); }
        catch (ArgumentException) { excessive = true; }
        check(excessive, "Unbounded physical currency copy was accepted.");
        check(CharacterCurrencyContracts.ValidSheetRow(20, 63, 0, 0, "흑와단 군표") &&
            !CharacterCurrencyContracts.ValidSheetRow(20, 1, 0, 0, "seal") && !CharacterCurrencyContracts.ValidSheetRow(20, 63, 0, 0, "") &&
            !CharacterCurrencyContracts.ValidSheetRow(999, 63, 0, 0, "unknown"), "Changed or unsupported static currency row passed shape check.");
    }

    private static async Task PersistAsync(string root, LedgerSession session, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var body = new CharacterInventoryProjector(2000); body.Begin(session);
        writer.TryEnqueue(body.Project(new(null, 7), At, 1).Observation!);
        var p = new CharacterCurrencyProjector(); p.Begin(session);
        foreach (var o in p.Project(Values(), At, 1).Observations) { writer.TryEnqueue(o); writer.TryEnqueue(o); }
        foreach (var o in p.Project(Values(75, 10), At.AddSeconds(1), 2).Observations) writer.TryEnqueue(o);
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var d = await reader.DashboardAsync(All);
        check(d.Holdings.Length == 11 && d.Holdings.Single(h => h.Asset.Id == 1).Quantity == 7 && d.Holdings.Single(h => h.Asset.Id == 29).Quantity == 10 &&
            d.Holdings.Single(h => h.Asset.Id == 25).Quantity == 0, "Saved wallets erased gil, omitted known zero or lost quantity.");
        check(d.Totals.IsEmpty && d.UnconfirmedFlows == 2 && (await reader.HistoryAsync(All)).Items.Length == 13,
            "Currency retries duplicated history or unknown flows entered confirmed totals.");
        var domain = new LedgerDomain("character", Character.ContentId, CharacterCurrencyProjector.WalletContainer(29)).ToString();
        var filter = All with { Domain = domain };
        var csvPath = Path.Combine(root, "mgp.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, filter, csvPath) == 3 &&
            (await File.ReadAllTextAsync(csvPath)).Contains("Unknown", StringComparison.Ordinal), "Currency filtered CSV lost raw quantity/unknown flow.");
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        try
        {
            check(browser.State.Error is null && browser.State.Dashboard!.Holdings.Single(h => h.Asset.Id == 29).Quantity == 10 &&
                browser.State.AssetTotals.Single(h => h.Asset.Id == 29) is { KnownQuantity: 10, IsCurrency: true },
                "Saved wallet did not reach actual screen browser DTOs.");
            browser.Refresh(filter, false); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Rows.Length == 2, "Related wallet history lost or duplicated records.");
        }
        finally { await browser.StopAsync(); }
        var gap = p.Project(Values(75, 10).Where(v => v.Asset.Id != 29).ToImmutableArray(), At.AddSeconds(2), 3);
        writer.ReportGap(session, gap.Gaps, "offline MGP view unavailable"); await writer.FlushAsync();
        d = await reader.DashboardAsync(All);
        check(LedgerViews.Holdings(d).Single(h => h.Asset.Id == 29).KnownQuantity is null &&
            d.Coverage.Single(c => c.Domain.Container == 2000).Coverage == DomainCoverage.LastKnown,
            "Currency gap became zero or invalidated legacy gil.");
        foreach (var o in p.Project(Values(75, 0), At.AddSeconds(3), 4).Observations) writer.TryEnqueue(o);
        await writer.FlushAsync();
        d = await reader.DashboardAsync(All);
        check(d.Holdings.Single(h => h.Asset.Id == 29).Quantity == 0 && d.UnconfirmedFlows == 2 && d.Totals.IsEmpty,
            "Currency rebaseline attributed hidden income/expense.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(root, "backup"));
        var manifest = await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Character);
        var backupReader = new LedgerReader(Path.Combine(backup.Directory, "ledger.db"), Character, LedgerPurpose.Character);
        check(manifest.LastCommit == writer.Status.LastCommit && (await backupReader.DashboardAsync(All)).Holdings.Single(h => h.Asset.Id == 20).Quantity == 75,
            "Validated backup lost supported currency wallet.");
    }
}
