using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>Duty income read as one source: the same records and amounts as its members, never more. Synthetic values only.</summary>
internal static class MoneyGroupScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var gil = new AssetKey(AssetNamespace.Item, 1); var character = new CharacterKey(GameRegion.Korea, 9951); var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000); var duty = new CapturePlace(1036, 4); var town = new CapturePlace(132);
        var path = Path.Combine(root, "money-group", "ledger.db"); var start = DateTimeOffset.UtcNow.AddHours(-3);
        long balance = 1000, sequence = 1, logs = 0; var second = 10;
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var matcher = new CharacterCauseMatcher(Stopwatch.Frequency); matcher.Begin(session);
        void Save(CaptureEnvelope value) { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Group fixture admission failed."); }
        long Mono(int s) => (1000L + s) * Stopwatch.Frequency;
        CaptureEnvelope Wallet(long before, long after, bool baseline, CapturePlace? place) => new(character, new(session.Id, CharacterInventoryProjector.Source, sequence++), start.AddSeconds(second), Mono(second), "offline-group/v1", "synthetic wallet",
            [new(wallet, 1, baseline, true, [new(gil, "Gil", true, baseline ? null : before, after)])],
            baseline ? [] : [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - before), Confidence.Unclassified, true, "synthetic", after < before)], Place: place);
        Save(Wallet(0, balance, true, null));
        void Receive(CapturePlace? place, params (uint Id, long Amount)[] parts)
        {
            second += 30; var total = parts.Sum(p => p.Amount);
            foreach (var (id, amount) in parts)
            {
                var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), id, CauseActor.Local, gil, amount, 0, start.AddSeconds(second), Mono(second), Place: place);
                Save(new(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], [])); matcher.AddLog(log);
            }
            var quantity = Wallet(balance, balance += total, false, place); Save(quantity); matcher.AddQuantity(quantity);
            foreach (var match in matcher.Advance(Mono(second + 5))) Save(match);
        }
        Receive(duty, (2246, 12000), (1258, 1220)); Receive(duty, (2244, 4320)); Receive(duty, (1258, 500)); Receive(town, (1258, 700)); second += 30; Save(Wallet(balance, balance += 300, false, town));
        await writer.FlushAsync();

        var range = new HistoryRange(start.AddMinutes(-1), start.AddHours(1)); var reader = new LedgerReader(path, character, LedgerPurpose.Character);
        var money = await reader.MoneyFlowAsync(range); var group = MoneySourceGroup.Duty; var row = money.Group(group);
        check(row is { Group: MoneySourceGroup.Duty } && row.Income(true) == 18040 && row.Income(false) == 0 && row.Expense(true) == 0, "The duty income sum is wrong.");
        var merged = money.GroupedSources();
        check(merged.Length == 2 && merged.Sum(r => r.Income(true)) == money.Income(true) && merged.Single(r => r.Group is null) is { Cause: FlowCause.GilObtained, EstimatedIncome: 700 } && money.UnresolvedIn == 300,
            "Reading sources as groups changed a total or hid a source.");
        check(MoneySourceGroups.Of([FlowCause.RouletteBonus, FlowCause.DutyGil]) == group && MoneySourceGroups.Of([FlowCause.RouletteBonus, FlowCause.GilObtained]) is null &&
            MoneySourceGroups.Of([]) is null && MoneySourceGroups.Of(default(System.Collections.Immutable.ImmutableArray<FlowCause>)) is null && Enum.GetValues<FlowCause>().Count(c => MoneySourceGroups.Of(c) is not null) == 4, "A source is in the wrong group.");

        var filter = money.History(group); var page = await reader.ActivitiesAsync(filter);
        check(page.Items.Length == 3 && page.Items.All(a => a.SelectedMoney is { Group: MoneySourceGroup.Duty }) && page.Items.Sum(a => a.SelectedMoney!.Income(true)) == 18040, "The group history does not add up to its row.");
        var single = await reader.ActivitiesAsync(money.History(FlowCause.RouletteBonus));
        check(single.Items.Length == 1 && single.Items[0].SelectedMoney is { Group: null, EstimatedIncome: 12000 }, "A member lost its own history.");
        var raw = await reader.HistoryAsync(filter); check(raw.Items.Length > 0 && (await reader.ActivitiesAsync(money.History())).Items.Length > page.Items.Length, "The group filter returned unrelated records.");
        var view = await reader.DashboardAsync(new(range));
        var review = await reader.SourceGilAsync(filter, view.Fence, view.Dataset, view.Revision);
        check(review.Total.Income(true) == 18040 && review.Increases == 3 && review.LargestIncreases[0].Amount.Income(true) == 13220 && review.Matches(view, filter) && !review.Matches(view, filter with { Group = null }), "The largest group amounts are wrong.");
        var statistics = await reader.StatisticsAsync(new(range, 1, wallet.ToString()) { ExactAsset = gil, Cause = FlowCause.RouletteBonus, Group = group }, StatisticsPeriod.Month, TimeZoneInfo.Utc);
        check(statistics.Rows.Select(r => r.Cause).Distinct().Order().SequenceEqual(new[] { FlowCause.RouletteBonus, FlowCause.AdventurerBonus, FlowCause.DutyGil }.Order()), "Statistics lost the stored sources of a group.");
        foreach (var (name, bad) in new[] { ("no first source", filter with { Cause = null, MoneyScope = null }), ("other source", filter with { Cause = FlowCause.NpcSale }), ("other member", filter with { Cause = FlowCause.DutyGil }), ("unknown group", filter with { Group = (MoneySourceGroup)9 }) })
        {
            var rejected = false; try { await reader.ActivitiesAsync(bad); } catch (ArgumentException) { rejected = true; }
            check(rejected, "An impossible group filter was accepted: " + name);
        }

        var browser = new LedgerBrowser(); browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        browser.Refresh(new(range)); await browser.PendingOperation; var home = browser.State;
        check(!browser.TryOpenRelatedHistory(home, home.MoneyFlow!.History(group, false), HistoryOrigin.Dashboard), "An empty confirmed group opened a history.");
        check(browser.TryOpenRelatedHistory(home, home.MoneyFlow!.History(group), HistoryOrigin.Dashboard), "The displayed group did not open."); await browser.PendingOperation;
        check(browser.State.Activities.Length == 3 && browser.State.Error is null && browser.State.HistoryReturn is not null, "The opened group shows other records.");
        check(browser.TryReturnFromHistory(browser.State), "The group history did not return."); await browser.PendingOperation;
        check(browser.State.Filter == new HistoryFilter(range) && browser.State.MoneyFlow!.Income(true) == money.Income(true), "Returning changed the page behind the group.");
        browser.Refresh(new(new HistoryRange(range.FromUtc.AddDays(-9), range.FromUtc.AddDays(-8)))); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.Group(group) is null && !browser.TryOpenRelatedHistory(browser.State, browser.State.MoneyFlow.History(group), HistoryOrigin.Dashboard), "A group without records can be opened.");

        // The same income by place. Another area of one duty is that duty; no saved place, and what a retainer received, stay unknown.
        var before = await reader.MoneyPlacesAsync(range, money.Fence);
        check(before.Matches(money) && before.Income == money.Income(true) && before.Rows.Length == 2 && before.Rows[0] is { Place: { Duty: 4 }, Income: 18040 } first && first.GroupedSources() is [{ Group: MoneySourceGroup.Duty }] && first.Sources.Length == 3 &&
            before.Rows[1] is { Place: { Territory: 132, Duty: 0 }, Income: 700 }, "Income by place is wrong.");
        Receive(duty with { Territory = 1037 }, (1258, 60)); Receive(new(1036), (1258, 5)); Receive(null, (1258, 90));
        Save(MarketSales.Build(new MarketSale(MarketSales.Several, 3, new(AssetNamespace.Item, 4551), 5, 60_000, 57_000), character, new(session.Id, MarketSales.Source, 1), start.AddSeconds(second + 5), Mono(second + 6)));
        await writer.FlushAsync(); var later = await reader.MoneyFlowAsync(range); var places = await reader.MoneyPlacesAsync(range); MoneyPlaceRow At(uint territory, uint dutyId) => places.Rows.Single(r => r.Place is { } p && p.Duty == dutyId && (dutyId > 0 || p.Territory == territory));
        check(places.Matches(later) && places.Income == later.Income(true) && later.Income(true) == 18740 + 60 + 5 + 90 + 57_000 && places.Rows.Length == 4 && At(0, 4).Income == 18100 && At(1036, 0).Income == 5 && At(132, 0).Income == 700, "A duty with two areas, or an area with the same number, was counted wrongly.");
        check(places.Rows[^1] is { Place: null, Income: 57_090 } unknown && unknown.Sources.Length == 2 && unknown.Sources[0].Cause is FlowCause.MarketSale && !places.Matches(money), "Income without a place was hidden or put somewhere.");
        var old = await reader.MoneyPlacesAsync(range, money.Fence); check(old.Rows.Length == 2 && old.Income == 18740 && (await reader.MoneyPlacesAsync(new(start.AddHours(-2), start.AddHours(-1)))).Rows.Length == 0, "Later records, or another period, are in the places.");
        var refused = false; try { await reader.MoneyPlacesAsync(range, places.Fence, Guid.NewGuid()); } catch (InvalidOperationException) { refused = true; } check(refused, "Places of another ledger were read.");
        browser.Refresh(new(range)); await browser.PendingOperation; check(browser.State.MoneyPlaces is null && browser.TryLoadMoneyPlaces(browser.State), "The places were not asked for."); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.MoneyPlaces is { } shown && shown.Matches(browser.State.MoneyFlow!) && shown.Income == later.Income(true), "The page has other places."); browser.Refresh(new(range)); await browser.PendingOperation; check(browser.State.MoneyPlaces is null, "Old places stayed after a new reading.");
        await browser.StopAsync();
        Console.WriteLine("Duty income as one source passed.");
    }
}
