using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CharacterDomainScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9551);
    private static readonly AssetKey Gear = new(AssetNamespace.Item, 4220);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter All = new(new(DateTimeOffset.UnixEpoch, At.AddDays(1)));
    private static CharacterBag Crystals(long first = 0) => new(2001,
        Enumerable.Range(2, 18).Select((id, i) => new InventoryValue(new(AssetNamespace.Item, (uint)id), i == 0 ? first : 0)).ToImmutableArray());
    private static CharacterBag Equipped(params InventoryValue[] values) => new(1000, values.ToImmutableArray());
    private static CharacterInventoryFrame Frame(CharacterBag? crystals = null, CharacterBag? gear = null, bool bagGear = false) =>
        new(Enumerable.Range(0, 4).Select(i => new CharacterBag(i, i == 0 && bagGear ? [new(Gear, 1)] : [default])).ToImmutableArray(), 0, crystals, gear);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = new CharacterInventoryProjector(2000); p.Begin(session);
        var baseline = p.Project(Frame(Crystals(20), Equipped(default(InventoryValue)), true), At, 1).Observation!;
        check(baseline.IsValid && baseline.Updates.Length == 7 && baseline.Flows.IsEmpty &&
            baseline.Updates.All(u => u.IsBaseline), "Additional domain baselines became flows.");
        check(!p.NeedsCrystals && !p.NeedsEquipped && baseline.Updates.Single(u => u.Domain.Container == 2001).Values.Count(v => v.After == 0) == 17,
            "Physical known-zero crystal rows were lost.");
        check(p.Project(Frame(Crystals(20), Equipped(default(InventoryValue)), true), At, 2).Observation is null,
            "Unchanged additional views recorded duplicate quantities.");
        var equip = p.Project(Frame(Crystals(20), Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(1), 3).Observation!;
        check(equip.Updates.Length == 2 && equip.Flows.IsEmpty && equip.Updates.SelectMany(u => u.Values).Sum(v => v.After - v.Before) == 0,
            "Bag-to-equipped move invented acquisition/expense.");
        var qty = p.Project(Frame(Crystals(17), Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(2), 4).Observation!;
        check(qty.Updates.Single().Values.Single() is { Before: 20, After: 17, IsCurrency: true } && qty.Flows.IsEmpty,
            "Crystal consumption inferred a confirmed cause.");
        var lost = p.Project(Frame(null, Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(3), 5);
        check(lost.Observation is null && lost.Gaps is [{ Container: 2001 }] && p.NeedsCrystals && !p.NeedsEquipped && !p.NeedsBags && !p.NeedsGil,
            "Crystal loss contaminated another domain or became zero.");
        check(p.Project(Frame(null, Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(4), 6).Gaps.IsEmpty, "Unknown crystal gap repeated.");
        var recovered = p.Project(Frame(Crystals(80), Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(5), 7).Observation!;
        check(recovered.Updates is [{ IsBaseline: true, Epoch: 2 }] && recovered.Updates[0].Values.All(v => v.Before is null) && recovered.Flows.IsEmpty,
            "Crystal gap reconciliation became income or kept old epoch.");
        var gearLost = p.Project(Frame(Crystals(80)), At.AddSeconds(6), 8);
        check(gearLost.Gaps is [{ Container: 1000 }] && !p.NeedsCrystals && p.NeedsEquipped, "Equipped gap affected crystals.");
        var hq = new AssetKey(AssetNamespace.Item, Gear.Id, true);
        var gearBack = p.Project(Frame(Crystals(80), Equipped(new InventoryValue(Gear, 1), new(hq, 1))), At.AddSeconds(7), 9).Observation!;
        check(gearBack.Updates is [{ IsBaseline: true, Epoch: 2 }] && gearBack.Updates[0].Values.Length == 2, "Gear quality variants collapsed.");
        var reordered = p.Project(Frame(Crystals(80), Equipped(new(hq, 1), new(Gear, 1))), At, 10);
        check(reordered.Observation is null, "Slot arrangement alone recorded quantity changes.");
        var bad = Crystals() with { Slots = Crystals().Slots.RemoveAt(0) };
        var invalid = false;
        try { p.Project(Frame(bad, Equipped(default(InventoryValue)), true), At, 11); } catch (ArgumentException) { invalid = true; }
        check(invalid && p.Project(Frame(Crystals(80), Equipped(new(hq, 1), new(Gear, 1))), At, 12).Observation is null,
            "Malformed crystal view mutated valid bag/equipped projector state.");
        foreach (var malformed in new[] { Crystals() with { Container = 12001 }, Crystals() with { Slots = Crystals().Slots.SetItem(1, Crystals().Slots[0]) },
                     Crystals() with { Slots = Crystals().Slots.SetItem(0, default) }, Crystals() with { Slots = Crystals().Slots.SetItem(0, new(new(AssetNamespace.Item, 2, true), 1)) } })
        {
            invalid = false;
            try { p.Project(Frame(malformed), At, 13); } catch (ArgumentException) { invalid = true; }
            check(invalid, "Wrong owner container, duplicate, missing or HQ crystal accepted.");
        }
        invalid = false;
        try { p.Project(Frame(Crystals(), Equipped(new InventoryValue(Gear, 0))), At, 14); } catch (ArgumentException) { invalid = true; }
        check(invalid, "Zero quantity item accepted as physical equipment.");
        var bounded = new CharacterInventoryProjector(2000); bounded.Begin(session);
        CharacterInventoryFrame Full(uint offset) => new(Enumerable.Range(0, 4).Select(c => new CharacterBag(c,
            Enumerable.Range(0, 60).Select(i => new InventoryValue(new(AssetNamespace.Item, offset + (uint)(c * 100 + i)), 1)).ToImmutableArray())).ToImmutableArray(),
            0, Crystals(10), Equipped(Enumerable.Range(0, 14).Select(i => new InventoryValue(new(AssetNamespace.Item, offset + 1000 + (uint)i), 1)).ToArray()));
        bounded.Project(Full(100), At, 1);
        var replacement = bounded.Project(Full(10000), At, 2).Observation!;
        check(replacement.IsValid && replacement.Updates.SelectMany(u => u.Values).Count() == 508,
            "Maximum bag/equipped replacement exceeded immutable ledger bound.");
        var gaps = p.Invalidate();
        check(gaps.Length == 7 && p.Invalidate().IsEmpty && p.NeedsCrystals && p.NeedsEquipped, "Full invalidation omitted additional domain.");
        p.Begin(new(Guid.NewGuid(), new(GameRegion.Korea, 9552)));
        var other = p.Project(Frame(Crystals(), Equipped(default(InventoryValue))), At, 15).Observation!;
        check(other.Id.Sequence == 1 && other.Updates.All(u => u.IsBaseline && u.Epoch == 1 && u.Domain.OwnerId == 9552), "Additional domains leaked across characters/session.");

        await PersistAsync(Path.Combine(root, "character-domains"), session, check);
        Console.WriteLine("Crystal/equipped projection, isolation and saved browser checks passed.");
    }

    private static async Task PersistAsync(string root, LedgerSession session, Action<bool, string> check)
    {
        var path = Path.Combine(root, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var p = new CharacterInventoryProjector(2000); p.Begin(session);
        var a = p.Project(Frame(Crystals(20), Equipped(default(InventoryValue)), true), At, 1).Observation!;
        writer.TryEnqueue(a); writer.TryEnqueue(a);
        writer.TryEnqueue(p.Project(Frame(Crystals(15), Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(1), 2).Observation!);
        await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Character);
        var dashboard = await reader.DashboardAsync(All);
        check(dashboard.Holdings.Count(h => h.Domain.Container == 2001) == 18 && dashboard.Holdings.Single(h => h.Asset.Id == 2).Quantity == 15,
            "Saved crystal known-zero coverage or current quantity disagrees.");
        check(dashboard.Holdings.Where(h => h.Asset == Gear).Sum(h => h.Quantity) == 1 && dashboard.Totals.IsEmpty && dashboard.UnconfirmedFlows == 0,
            "Saved internal equipment transfer/unknown crystal delta became confirmed flow.");
        check((await reader.HistoryAsync(All)).Items.Length == 2, "Additional domain retries duplicated history.");
        var gap = p.Project(Frame(null, Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(2), 3);
        writer.ReportGap(session, gap.Gaps, "offline crystal unavailable"); await writer.FlushAsync();
        dashboard = await reader.DashboardAsync(All);
        check(dashboard.Coverage.Single(c => c.Domain.Container == 2001).Coverage == DomainCoverage.Gap &&
            dashboard.Coverage.Single(c => c.Domain.Container == 1000).Coverage == DomainCoverage.LastKnown,
            "Stored crystal gap damaged equipment coverage.");
        var summaries = LedgerViews.Holdings(dashboard);
        check(summaries.Single(h => h.Asset.Id == 2).KnownQuantity is null, "Gap crystal old value appeared as known zero/quantity.");
        writer.TryEnqueue(p.Project(Frame(Crystals(0), Equipped(new InventoryValue(Gear, 1))), At.AddSeconds(3), 4).Observation!);
        await writer.FlushAsync();
        var browser = new LedgerBrowser(); browser.Open(path, Character, LedgerPurpose.Character); await browser.PendingOperation;
        try
        {
            check(browser.State.Error is null && browser.State.Dashboard!.Holdings.Single(h => h.Asset.Id == 2) is { Quantity: 0, Domain.Container: 2001 } &&
                browser.State.Dashboard.Coverage.All(c => c.Coverage == DomainCoverage.LastKnown), "Stored additional domains did not reach actual UI browser or clear gap.");
            browser.Refresh(All with { ItemId = 2 }); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Rows.Length >= 2,
                "Crystal-related history filter lost saved records.");
        }
        finally { await browser.StopAsync(); }
    }
}

