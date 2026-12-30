using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>What the analysis pages read: changed items, two periods with grouped sources, one source over time and the balance. Synthetic values only.</summary>
internal static class AnalysisScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var gil = new AssetKey(AssetNamespace.Item, 1); var potion = new AssetKey(AssetNamespace.Item, 4551); var fine = new AssetKey(AssetNamespace.Item, 4551, isHq: true); var wood = new AssetKey(AssetNamespace.Item, 5333);
        var character = new CharacterKey(GameRegion.Korea, 9953); var session = new LedgerSession(Guid.NewGuid(), character); var middle = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(-3).AddHours(6), TimeSpan.Zero);
        var wallet = new LedgerDomain("character", character.ContentId, 2000); var bag = new LedgerDomain("character", character.ContentId, 0); var chest = new LedgerDomain("character", character.ContentId, 3500);
        var path = Path.Combine(root, "analysis", "ledger.db"); long balance = 50_000, sequence = 0, logs = 0;
        var held = new Dictionary<(LedgerDomain, AssetKey), long> { [(bag, potion)] = 5, [(bag, fine)] = 2, [(bag, wood)] = 30, [(chest, wood)] = 0 };
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var matcher = new CharacterCauseMatcher(Stopwatch.Frequency); matcher.Begin(session);
        DateTimeOffset At(int minute) => middle.AddMinutes(minute); long Mono(int minute) => (100_000L + minute * 60) * Stopwatch.Frequency;
        void Save(CaptureEnvelope value) { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Analysis fixture admission failed."); }
        CaptureEnvelope Observe(int minute, bool baseline, long before, params (LedgerDomain Domain, AssetKey Asset, long? Before, long After)[] items)
        {
            var updates = new List<DomainUpdate>();
            if (baseline || before != balance) updates.Add(new(wallet, 1, baseline, true, [new(gil, "Gil", true, baseline ? null : before, balance)]));
            foreach (var place in items.GroupBy(i => i.Domain)) updates.Add(new(place.Key, 1, baseline, true, [.. place.Select(i => new BalanceValue(i.Asset, "Item " + i.Asset.Id, false, i.Before, i.After))]));
            return new(character, new(session.Id, CharacterInventoryProjector.Source, ++sequence), At(minute), Mono(minute), "offline/v1", "synthetic", [.. updates],
                baseline || before == balance ? [] : [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(balance - before), Confidence.Unclassified, true, "synthetic", balance < before)]);
        }
        void Change(int minute, long change, (uint Id, AssetKey Asset, long Count, long Value)[] causes, params (LedgerDomain Domain, AssetKey Asset, long Change)[] items)
        {
            var before = balance; balance += change;
            foreach (var cause in causes)
            {
                var record = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), cause.Id, CauseActor.Local, cause.Asset, cause.Count, cause.Value, At(minute), Mono(minute), Place: new(132));
                Save(new(character, record.Id, record.ObservedAt, record.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(record), [], [])); matcher.AddLog(record);
            }
            var observed = Observe(minute, false, before, [.. items.Select(i => { var old = held[(i.Domain, i.Asset)]; held[(i.Domain, i.Asset)] = old + i.Change; return (i.Domain, i.Asset, (long?)old, old + i.Change); })]);
            Save(observed); matcher.AddQuantity(observed); foreach (var match in matcher.Advance(Mono(minute) + 5 * Stopwatch.Frequency)) Save(match);
        }
        Save(Observe(-55, true, 0, held.Select(pair => (pair.Key.Item1, pair.Key.Item2, (long?)null, pair.Value)).ToArray()));
        // The hour before, then the hour that is looked at.
        Change(-50, 6000, [(2246, gil, 6000, 0)]); Change(-40, -415, [(1687, potion, 1, 415)], (bag, potion, 1)); Change(-30, 100, [(1258, gil, 100, 0)]);
        Change(5, 16320, [(2246, gil, 12000, 0), (2244, gil, 4320, 0)]); Change(10, -830, [(1687, potion, 2, 830)], (bag, potion, 2)); Change(15, 240, [(1688, wood, 4, 240)], (bag, wood, -4));
        Change(20, 0, [], (bag, wood, -10), (chest, wood, 10)); Change(25, 0, [], (bag, fine, 1)); Change(26, 0, [], (bag, fine, -1)); Change(30, 0, [], (bag, potion, -1)); Change(35, -77, []);
        await writer.FlushAsync();

        var range = new HistoryRange(middle, At(60)); var reader = new LedgerReader(path, character, LedgerPurpose.Character);
        var changes = await reader.AssetChangesAsync(range); AssetChange Row(AssetKey asset) => changes.Rows.Single(r => r.Asset == asset);
        check(changes.Rows.Select(r => r.Asset).SequenceEqual([gil, potion, fine, wood]), "The latest changed asset is not first.");
        check(Row(potion) is { Gained: 2, Lost: 1, Net: 1, Records: 2 } && Row(potion).LastAt == At(30), "Gained and lost quantities are wrong.");
        check(Row(wood) is { Gained: 0, Lost: 4, Records: 1 }, "A move between two places counts as a change.");
        check(Row(fine) is { Gained: 1, Lost: 1, Net: 0 } && Row(gil).Net == 16320 - 830 + 240 - 77, "Another quality is mixed in, or the balance does not add up.");
        foreach (var row in changes.Rows)
        {
            var saved = await reader.ActivitiesAsync(changes.History(row));
            check(saved.Items.Sum(a => a.Amounts.Single(x => x.Asset == row.Asset).Change ?? 0) == row.Net, "The records of a changed asset do not add up: " + row.Asset.Id);
        }
        check((await reader.AssetChangesAsync(new(At(-60), middle))).Rows.Single(r => r.Asset == potion) is { Gained: 1, Lost: 0 } && !(await reader.AssetChangesAsync(new(At(-60), middle))).Rows.Any(r => r.Asset == wood), "A starting quantity counts as gained.");
        check((await reader.AssetChangesAsync(new(At(120), At(180)))).Rows.IsEmpty && (await reader.AssetChangesAsync(range, fence: 0)).Rows.IsEmpty, "Changes appear where nothing was saved.");
        var rejected = 0; foreach (var wrong in new Func<Task>[] { () => reader.AssetChangesAsync(new(At(5), At(5))), () => reader.AssetChangesAsync(range, dataset: Guid.NewGuid()), () => reader.AssetChangesAsync(range, revision: Guid.NewGuid()) })
            try { await wrong(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException) { rejected++; }
        check(rejected == 3, "A request for another ledger was answered.");

        // One source and one group over time.
        var trend = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc); var money = await reader.MoneyFlowAsync(range); var duty = MoneySourceGroups.Causes(MoneySourceGroup.Duty);
        check(trend.PointsOf(duty).Sum(p => p.Amounts.Income(true)) == 16320 && trend.PointsOf(duty).All(p => p.Amounts.Expense(true) == 0 && !p.HasUnresolvedGil()) && trend.PointsOf([FlowCause.NpcPurchase]).Sum(p => p.Amounts.Expense(true)) == 830, "One source over time does not add up.");
        check(trend.PointsOf([FlowCause.MailReceived]).All(p => !p.HasEvidence) && trend.PointsOf(duty).Length == trend.Points.Length, "A source without records has evidence.");
        var point = trend.Points.Single(p => p.HasEvidence);
        foreach (var (filter, amount) in new[] { (trend.History(point, MoneySourceGroup.Duty), 16320L), (trend.History(point, FlowCause.RouletteBonus), 12000), (trend.History(point, FlowCause.NpcSale), 240) })
        {
            check(trend.OffersHistory(filter) && (await reader.ActivitiesAsync(filter)).Items.Sum(a => a.SelectedMoney!.Income(true)) == amount, "The records of one source in one interval do not add up: " + amount);
            check(!trend.OffersHistory(filter with { Range = new(range.FromUtc, range.FromUtc.AddMinutes(1)) }), "Another interval was offered.");
        }

        // The largest amounts first: the same records, sorted by the amount that each row shows.
        static long Size(LedgerActivity a) => a.SelectedMoney is { } m ? m.Income(true) + m.Expense(true) : a.UnresolvedAmount is { } u ? u.Increase + u.Decrease : Math.Abs(a.Amounts.FirstOrDefault(x => x.Asset.Id == 1)?.Change ?? 0);
        var wide = new HistoryRange(At(-60), At(60)); var all = await reader.MoneyFlowAsync(wide);
        foreach (var (filter, name) in new[] { (new HistoryFilter(wide), "all"), (all.History(), "gil"), (all.History(true), "income"), (all.History(false), "expense"), (all.UnresolvedHistory(), "unknown"), (all.History(MoneySourceGroup.Duty), "group"), (all.History(FlowCause.RouletteBonus), "source"), (all.History(FlowCause.GilObtained), "none") })
        {
            var dated = (await reader.ActivitiesAsync(filter)).Items; var largest = await reader.ActivitiesAsync(filter with { Largest = true });
            check(largest.Items.Select(a => a.RootCommit).ToHashSet().SetEquals(dated.Select(a => a.RootCommit)) && largest.Items.Select(Size).SequenceEqual(dated.Select(Size).OrderDescending()), "The largest amounts are not first, or records are missing: " + name);
            var top = await reader.ActivitiesAsync(filter with { Largest = true }, pageSize: 1); check(top.Next is null && (dated.IsEmpty ? top.Items.IsEmpty : Size(top.Items.Single()) == dated.Max(Size)), "The largest record is not alone on a page of one: " + name);
        }
        var second = false; try { await reader.ActivitiesAsync(new HistoryFilter(wide) { Largest = true }, cursor: new(1, 1)); } catch (ArgumentException) { second = true; }
        check(second, "A second page of the largest amounts was read.");

        // Two periods with grouped sources.
        var browser = new LedgerBrowser { AssetNames = (asset, saved, _, _) => ValueTask.FromResult(asset.Id == 4551 ? "하이포션" : saved) };
        browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation; browser.Refresh(new(range)); await browser.PendingOperation;
        check(browser.TryLoadMoneyComparison(browser.State), "Two periods were not read."); await browser.PendingOperation; var pair = browser.State.PeriodComparison!;
        var grouped = pair.Lines(MoneyComparisonMetric.Income, true, true); var single = pair.Lines(MoneyComparisonMetric.Income, true); var line = grouped.Single(l => l.Group == MoneySourceGroup.Duty);
        check(line.Amounts is { Previous: 6000 or 6100, Current: 16320 } && line.Amounts.Change == 16320 - line.Amounts.Previous && single.All(l => l.Group is null) && single.Length > grouped.Length, "Grouped sources are wrong.");
        foreach (var lines in new[] { grouped, single }) check(lines.Sum(l => l.Amounts.Previous ?? 0) == pair.Previous.Income(true) && lines.Sum(l => l.Amounts.Current ?? 0) == pair.Current.Income(true), "The compared sources do not add up.");
        check(new[] { pair.Previous, pair.Current }.All(m => pair.OffersHistory(m.History(MoneySourceGroup.Duty)) && pair.OffersHistory(m.History(true)) && pair.OffersHistory(m.History(false)) && !pair.OffersHistory(m.History(FlowCause.MailReceived))), "The compared amounts do not lead to their records.");
        check(browser.TryOpenRelatedHistory(browser.State, pair.Previous.History(MoneySourceGroup.Duty), HistoryOrigin.Dashboard), "The earlier group did not open."); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Activities.Sum(a => a.SelectedMoney!.Income(true)) == line.Amounts.Previous && browser.TryReturnFromHistory(browser.State), "The earlier group does not add up."); await browser.PendingOperation;
        check(browser.State.PeriodComparison is not null && browser.TryCloseMoneyComparison(browser.State), "The two periods were lost on return."); await browser.PendingOperation;

        // The balance and each step of it.
        check(browser.TryLoadWalletBalances(browser.State, StatisticsPeriod.Day), "The balance was not read."); await browser.PendingOperation; var page = browser.State.WalletBalances!; var last = page.Points.Length - 1;
        check(page.Points[^1].Quantity == balance && page.Points[^1].Quantity - page.Points[last - 1].Quantity == money.ObservedNet, "The balance does not follow the changes.");
        check(browser.TryOpenRelatedHistory(browser.State, page.WalletHistory(last), HistoryOrigin.Dashboard), "One step of the balance did not open."); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Activities.Sum(a => a.Amounts.Single(x => x.Asset == gil).Change ?? 0) == money.ObservedNet && browser.TryReturnFromHistory(browser.State), "The records of one step do not add up."); await browser.PendingOperation;
        check(browser.State.WalletBalances is not null && browser.TryCloseWalletBalances(browser.State), "The balance was lost on return."); await browser.PendingOperation;

        // Changed items: shown names, one item, back again, and nothing left from another period.
        check(browser.TryLoadAssetChanges(browser.State), "The changed items were not read."); await browser.PendingOperation; var shown = browser.State.AssetChanges!;
        check(shown.Rows.Single(r => r.Asset == potion).Name == "하이포션" && shown.Rows.Length == 4 && shown.Fence == browser.State.Dashboard!.Fence, "The changed items do not carry the shown names.");
        check(browser.TryOpenRelatedHistory(browser.State, shown.History(shown.Rows.Single(r => r.Asset == wood)), HistoryOrigin.Dashboard), "A changed item did not open."); await browser.PendingOperation;
        check(browser.State.Activities.Length == 2 && browser.TryReturnFromHistory(browser.State), "A changed item has other records."); await browser.PendingOperation;
        check(ReferenceEquals(browser.State.AssetChanges, shown), "The changed items were lost on return.");
        browser.Refresh(new(new HistoryRange(At(-60), middle))); await browser.PendingOperation; check(browser.State.AssetChanges is null, "The changed items of another period stayed.");
        await browser.StopAsync();
        Console.WriteLine("Analysis reading passed.");
    }
}
