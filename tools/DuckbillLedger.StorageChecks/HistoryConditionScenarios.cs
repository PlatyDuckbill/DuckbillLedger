using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>The conditions of the history page: one direction, an item name, and a period that stays. Synthetic values only.</summary>
internal static class HistoryConditionScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var gil = new AssetKey(AssetNamespace.Item, 1); var potion = new AssetKey(AssetNamespace.Item, 4551); var fine = new AssetKey(AssetNamespace.Item, 4551, isHq: true); var wood = new AssetKey(AssetNamespace.Item, 5333);
        var character = new CharacterKey(GameRegion.Korea, 9952); var session = new LedgerSession(Guid.NewGuid(), character); var start = DateTimeOffset.UtcNow.AddHours(-2);
        var wallet = new LedgerDomain("character", character.ContentId, 2000); var bag = new LedgerDomain("character", character.ContentId, 0); var town = new CapturePlace(132);
        var path = Path.Combine(root, "history-conditions", "ledger.db"); long balance = 50_000, sequence = 0, logs = 0; var second = 10;
        var held = new Dictionary<AssetKey, long> { [potion] = 5, [fine] = 2, [wood] = 30 };
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var matcher = new CharacterCauseMatcher(Stopwatch.Frequency); matcher.Begin(session);
        long Mono(int s) => (1000L + s) * Stopwatch.Frequency;
        void Save(CaptureEnvelope value) { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Condition fixture admission failed."); }
        // As in the game reader, a changed bag has no flow of its own. Only the wallet has one.
        CaptureEnvelope Observe(bool baseline, long before, params (AssetKey Asset, long? Before, long After)[] items)
        {
            var updates = new List<DomainUpdate>();
            if (baseline || before != balance) updates.Add(new(wallet, 1, baseline, true, [new(gil, "Gil", true, baseline ? null : before, balance)]));
            if (items.Length > 0) updates.Add(new(bag, 1, baseline, true, [.. items.Select(i => new BalanceValue(i.Asset, "Item " + i.Asset.Id, false, i.Before, i.After))]));
            return new(character, new(session.Id, CharacterInventoryProjector.Source, ++sequence), start.AddSeconds(second), Mono(second), "offline/v1", "synthetic", [.. updates],
                baseline || before == balance ? [] : [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(balance - before), Confidence.Unclassified, true, "synthetic", balance < before)]);
        }
        void Change(long change, uint log, AssetKey asset, long quantity, long count, long value)
        {
            second += 30; var before = balance; balance += change; (AssetKey, long?, long)[] items = [];
            if (asset != gil) { var old = held[asset]; held[asset] = old + quantity; items = [(asset, old, old + quantity)]; }
            if (log != 0)
            {
                var record = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), log, CauseActor.Local, asset, count, value, start.AddSeconds(second), Mono(second), Place: town);
                Save(new(character, record.Id, record.ObservedAt, record.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(record), [], [])); matcher.AddLog(record);
            }
            var observed = Observe(false, before, items); Save(observed); matcher.AddQuantity(observed);
            foreach (var match in matcher.Advance(Mono(second + 5))) Save(match);
        }
        Save(Observe(true, 0, held.Select(pair => (pair.Key, (long?)null, pair.Value)).ToArray()));
        Change(700, 1258, gil, 0, 700, 0); Change(-830, 1687, potion, 2, 2, 830); Change(240, 1688, wood, -4, 4, 240); Change(-55, 0, gil, 0, 0, 0); Change(0, 0, fine, -1, 0, 0); Change(90, 0, gil, 0, 0, 0);
        await writer.FlushAsync();

        var range = new HistoryRange(start.AddMinutes(-1), start.AddHours(1)); var reader = new LedgerReader(path, character, LedgerPurpose.Character);
        var money = await reader.MoneyFlowAsync(range); var income = await reader.ActivitiesAsync(money.History(true)); var expense = await reader.ActivitiesAsync(money.History(false));
        check(money.Income(true) > 0 && money.Expense(true) > 0 && income.Items.Sum(a => a.SelectedMoney!.Income(true)) == money.Income(true) && income.Items.All(a => a.SelectedMoney is { } m && m.Income(true) > 0 && m.Expense(true) == 0), "The income history does not add up to the income.");
        check(expense.Items.Sum(a => a.SelectedMoney!.Expense(true)) == money.Expense(true) && expense.Items.All(a => a.SelectedMoney is { } m && m.Expense(true) > 0 && m.Income(true) == 0), "The expense history does not add up to the expense.");
        var unknown = await reader.ActivitiesAsync(money.UnresolvedHistory()); var whole = await reader.ActivitiesAsync(new(range));
        check(!income.Items.Concat(expense.Items).Select(a => a.RootCommit).Intersect(unknown.Items.Select(a => a.RootCommit)).Any() && unknown.Items.Length == 2 &&
            income.Items.Concat(expense.Items).Concat(unknown.Items).All(a => whole.Items.Any(w => w.RootCommit == a.RootCommit)), "Known and unknown changes are mixed.");
        check((await reader.HistoryAsync(money.History(true))).Items.Length >= income.Items.Length && (await reader.DashboardAsync(money.History(true))).Fence == money.Fence, "The stored records of one direction cannot be read.");
        var rejected = false; try { await reader.ActivitiesAsync(money.History(true) with { Cause = FlowCause.NpcSale }); } catch (ArgumentException) { rejected = true; }
        check(rejected, "One direction and one source were accepted together.");

        var assets = await reader.ChangedAssetsAsync();
        check(assets.Select(a => a.Asset).ToHashSet().SetEquals([gil, potion, fine, wood]), "The changed assets are incomplete.");
        var browser = new LedgerBrowser { AssetNames = (asset, saved, _, _) => ValueTask.FromResult(asset.Id switch { 4551 => "하이포션", 5333 => "밤나무 원목", _ => saved }) };
        browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation; browser.Refresh(new(range)); await browser.PendingOperation;
        async Task<LedgerBrowserState> Show(HistoryFilter filter) { if (!browser.TryShowHistory(browser.State, filter)) throw new InvalidOperationException("The history did not open."); await browser.PendingOperation; return browser.State; }
        var named = await Show(new(range) { Named = AssetNameFilter.For("  포션 ") });
        check(named.Error is null && named.Filter.Named is { Text: "포션", Count: 2 } && named.Activities.Length == 2 && named.Activities.All(a => a.Amounts.Any(x => x.Asset.Id == 4551 && x.Change is not (null or 0))), "A shown name did not find the changes of its items.");
        check((await Show(named.Filter with { Named = AssetNameFilter.For("없는 이름") })).Activities.IsEmpty && browser.State.Filter.Named is { Count: 0 } && browser.State.Error is null, "A name without records is an error or finds something.");
        var both = await Show(money.History(false) with { Named = AssetNameFilter.For("하이") });
        check(both.Activities.Length == 1 && both.Activities[0].SelectedMoney!.Expense(true) == 830 && (await Show(money.History(true) with { Named = AssetNameFilter.For("하이") })).Activities.IsEmpty, "A name and a direction do not narrow each other.");
        check(AssetNameFilter.For("   ") is null && AssetNameFilter.For(new string('가', 90))!.Text.Length == 64 && AssetNameFilter.For("가") == new AssetNameFilter("가"), "The searched text is not normalized.");
        // A new kind of item saved during the search is found by the next reading.
        held[new(AssetNamespace.Item, 4552)] = 0; Change(-10, 0, new(AssetNamespace.Item, 4552), 1, 0, 0); await writer.FlushAsync();
        browser.AssetNames = (asset, saved, _, _) => ValueTask.FromResult(asset.Id is 4551 or 4552 ? "하이포션" : saved);
        await Show(new(range) { Named = AssetNameFilter.For("포션") }); browser.Refresh(); await browser.PendingOperation;
        check(browser.State.Activities.Length == 3 && browser.State.Filter.Named!.Count == 3, "A new item is missing from the search.");

        // The period keeps following today, whatever the conditions are.
        browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisMonth); await browser.PendingOperation; var month = browser.State;
        check(browser.TryOpenRelatedHistory(month, month.MoneyFlow!.History(true), HistoryOrigin.Dashboard), "The displayed income did not open."); await browser.PendingOperation;
        var moved = await Show(browser.State.MoneyFlow!.History(false));
        check(moved.MoneyPeriod == MoneyPeriodPreset.ThisMonth && moved.HistoryReturn is null && moved.Filter.MoneyScope == MoneyHistoryScope.Expense, "Other records of the same period lost the period.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.Last7Days, moved.Filter); await browser.PendingOperation;
        check(browser.State is { MoneyPeriod: MoneyPeriodPreset.Last7Days, Filter.MoneyScope: MoneyHistoryScope.Expense } && browser.State.MoneyFlow!.Range == browser.State.Filter.Range, "Another period lost the condition.");
        var fixedRange = await Show(browser.State.MoneyFlow!.History() with { Range = range });
        check(fixedRange is { MoneyPeriod: null, UsesDefaultPeriod: false } && fixedRange.Filter.Range == range && !browser.TryShowHistory(month, new(range)), "A fixed range follows today, or an old page was accepted.");
        browser.Refresh(new(new HistoryRange(range.FromUtc.AddDays(-9), range.FromUtc.AddDays(-8)))); await browser.PendingOperation;
        check(!browser.TryOpenRelatedHistory(browser.State, browser.State.MoneyFlow!.History(true), HistoryOrigin.Dashboard), "Income without records can be opened.");
        await browser.StopAsync();
        Console.WriteLine("History conditions passed.");
    }
}
