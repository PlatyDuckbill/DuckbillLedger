using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyPeriodScenarios
{
    // Synthetic artifact-only Character-purpose ledger exercises the live source guard.
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9954);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var clock = new Clock(DateTimeOffset.Parse("2026-12-31T23:59:50Z"));
        var path = Path.Combine(root, "money-periods", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        long sequence = 0, balance = 1000;
        async Task<CaptureEnvelope> Save(long? before, long after)
        {
            var envelope = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, ++sequence),
                clock.GetUtcNow().AddMilliseconds(-1), clock.GetTimestamp(), "offline-money-periods/v1", "synthetic period data",
                [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, after)])],
                before is { } b && b != after ? [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - b),
                    Confidence.Unclassified, true, "synthetic unknown", IsOutflow: after < b)] : []);
            if (writer.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Period fixture admission failed.");
            await writer.FlushAsync(); balance = after; return envelope;
        }
        CharacterRecordingStatus Live() => new(RecordingPhase.Ready, session, path, writer.Status, null, null);
        var browser = new LedgerBrowser(defaultMonths: 3, timeProvider: clock);
        await Save(null, balance); await Save(balance, balance + 10);
        browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        browser.Refresh(new(browser.State.Filter.Range, ItemId: 1, Domain: wallet.ToString(), Confidence: Confidence.Unclassified,
            UnresolvedMoneyOnly: true), false); await browser.PendingOperation;
        browser.SelectMoneyPeriod(MoneyPeriodPreset.Today); await browser.PendingOperation;
        var today = browser.State;
        check(today.Error is null && today.MoneyPeriod == MoneyPeriodPreset.Today && !today.UsesDefaultPeriod && today.Filter.ItemId is null &&
            today.Filter.Domain is null && today.Filter.Confidence is null && !today.Filter.UnresolvedMoneyOnly && today.Detail is null && today.ActivityDetail is null,
            "Period selection kept narrowed filters/details or did not select current calendar range.");
        check(today.Filter.Range.FromUtc == DateTimeOffset.Parse("2026-12-31T00:00:00Z") && today.MoneyFlow!.UnresolvedIn == 10 && today.MoneyFlow.Income(true) == 0,
            "Today lost raw unknown money or counted baseline as income.");
        check(browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Following && browser.RefreshMoneyDashboard(Live()),
            "Current preset failed to adopt saved live session."); await browser.PendingOperation;
        var idle = browser.PendingOperation;
        for (var i = 0; i < 100; i++) browser.MoneyDashboardStatus(Live());
        check(!browser.RefreshMoneyDashboard(Live()) && ReferenceEquals(idle, browser.PendingOperation), "Unchanged same-day status scheduled SQL.");
        check(browser.TryLoadWalletBalances(browser.State, StatisticsPeriod.Day), "Saved live wallet selection rejected.");
        await browser.PendingOperation;
        var beforeMidnight = browser.State;
        var heldWallet = browser.PendingOperation;
        clock.Advance(TimeSpan.FromSeconds(20));
        check(beforeMidnight.WalletBalances?.Points[^1].Quantity == balance &&
            browser.MoneyDashboardStatus(Live()) is { Mode: MoneyDashboardMode.Inspecting, PeriodChanged: true } &&
            !browser.RefreshMoneyDashboard(Live()) && ReferenceEquals(heldWallet, browser.PendingOperation) &&
            browser.TryCloseWalletBalances(beforeMidnight), "Day rollover displaced the inspected body wallet.");
        var status = browser.MoneyDashboardStatus(Live());
        check(!status.PendingSavedChanges && status.PeriodChanged && browser.RefreshMoneyDashboard(Live()),
            "Day rollover with no new commit did not advance current period."); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == DateTimeOffset.Parse("2027-01-01T00:00:00Z") && browser.State.MoneyFlow!.UnresolvedIn == 0 &&
            browser.State.MoneyFlow.LastBalance == balance && browser.State.MoneyFlow.ObservedNet is null,
            "New day included prior-day money or invented an observed zero balance/delta.");
        check(!browser.MoneyDashboardStatus(Live()).PeriodChanged && !browser.RefreshMoneyDashboard(Live()), "Completed day rollover caused query loop.");
        check(browser.TryLoadWalletBalances(browser.State, StatisticsPeriod.Day), "Current-day wallet did not reopen.");
        await browser.PendingOperation;
        var beforeAppend = browser.State;
        var heldAppend = browser.PendingOperation;
        var savedBalance = balance;
        clock.Advance(TimeSpan.FromSeconds(3)); await Save(balance, balance + 50);
        check(browser.MoneyDashboardStatus(Live()) is { Mode: MoneyDashboardMode.Inspecting, PendingSavedChanges: true } &&
            !browser.RefreshMoneyDashboard(Live()) && ReferenceEquals(heldAppend, browser.PendingOperation) &&
            beforeAppend.WalletBalances?.Points[^1].Quantity == savedBalance && browser.TryCloseWalletBalances(beforeAppend),
            "A new commit replaced the inspected balance or failed to signal pending changes.");
        check(browser.RefreshMoneyDashboard(Live()), "Current today did not follow new saved money."); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.UnresolvedIn == 50 && browser.State.MoneyFlow.LastBalance == balance, "Today kept prior-day unresolved totals.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisMonth); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == DateTimeOffset.Parse("2027-01-01T00:00:00Z"), "This-month preset used rolling days.");
        clock.Set("2027-02-01T00:00:00Z");
        var held = browser.PendingOperation;
        check(browser.MoneyDashboardStatus(Live(), enabled: false) is { Mode: MoneyDashboardMode.Paused, PeriodChanged: true } &&
            !browser.RefreshMoneyDashboard(Live(), enabled: false) && ReferenceEquals(held, browser.PendingOperation), "Paused month rollover changed SQL view.");
        check(browser.MoneyDashboardStatus(Live(), inspecting: true).Mode == MoneyDashboardMode.Inspecting &&
            !browser.RefreshMoneyDashboard(Live(), inspecting: true), "Month rollover displaced inspected detail.");
        check(browser.TryLoadMoneyComparison(browser.State), "Calendar comparison was unavailable at month rollover.");
        await browser.PendingOperation;
        var comparison = browser.State;
        var comparisonRead = browser.PendingOperation;
        check(comparison.PeriodComparison?.Periods.Current.FromUtc==DateTimeOffset.Parse("2027-01-01T00:00:00Z") &&
            comparison.PeriodComparison.Periods.Previous.FromUtc==DateTimeOffset.Parse("2026-12-01T00:00:00Z") &&
            browser.MoneyDashboardStatus(Live()) is {Mode:MoneyDashboardMode.Inspecting,PeriodChanged:true} &&
            !browser.RefreshMoneyDashboard(Live()) && ReferenceEquals(comparisonRead,browser.PendingOperation) &&
            browser.TryCloseMoneyComparison(comparison), "Pending month rollover changed either comparison period.");
        check(browser.RefreshMoneyDashboard(Live()), "Resumed month rollover did not refresh."); await browser.PendingOperation;
        check(browser.State.Filter.Range == new HistoryRange(clock.GetUtcNow(), clock.GetUtcNow().AddTicks(1)) && browser.State.Error is null &&
            browser.State.MoneyFlow!.ObservedNet is null, "Exact-midnight month produced invalid range or invented observations.");
        check(!browser.RefreshMoneyDashboard(Live()), "Exact-midnight one-tick range repeated refresh.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisWeek); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == DateTimeOffset.Parse("2027-02-01T00:00:00Z"), "Week did not start on Monday.");
        clock.Set("2027-02-08T00:00:05Z");
        check(browser.RefreshMoneyDashboard(Live()), "New Monday did not follow current week."); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == DateTimeOffset.Parse("2027-02-08T00:00:00Z"), "Current week retained previous Monday.");
        foreach (var (preset, days) in new[] { (MoneyPeriodPreset.Last7Days, 7), (MoneyPeriodPreset.Last30Days, 30) })
        {
            browser.SelectMoneyPeriod(preset); await browser.PendingOperation;
            check(browser.State.Filter.Range.ToUtc - browser.State.Filter.Range.FromUtc == TimeSpan.FromDays(days) &&
                browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Following, "Rolling preset lost duration/following semantics.");
            clock.Advance(TimeSpan.FromDays(1));
            check(browser.RefreshMoneyDashboard(Live()), "Rolling duration failed to move on next day without commits."); await browser.PendingOperation;
            check(browser.State.Filter.Range.ToUtc == clock.GetUtcNow(), "Rolling period kept old upper bound.");
        }
        browser.SelectMoneyPeriod(MoneyPeriodPreset.AllTime); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == DateTimeOffset.UnixEpoch && browser.State.MoneyFlow!.UnresolvedIn == 60 &&
            browser.State.MoneyFlow.Income(true) == 0, "All-records range changed baseline/unclassified accounting.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        browser.NextMoneyTrend(); await browser.PendingOperation;
        clock.Advance(TimeSpan.FromDays(1));
        check(browser.MoneyDashboardStatus(Live()) is { Mode: MoneyDashboardMode.Inspecting, PeriodChanged: true } &&
            !browser.RefreshMoneyDashboard(Live()), "Calendar rollover displaced an older chart window on a selected current preset.");
        browser.NextMoneyTrend(first: true); await browser.PendingOperation;
        check(browser.RefreshMoneyDashboard(Live()), "Returning to newest graph did not resume selected current preset."); await browser.PendingOperation;
        check(browser.State.MoneyPeriod == MoneyPeriodPreset.AllTime && !browser.MoneyDashboardStatus(Live()).PeriodChanged,
            "Resumed graph lost chosen period or repeatedly advanced it.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.PreviousMonth); await browser.PendingOperation;
        var january = browser.State.Filter.Range;
        check(january == new HistoryRange(DateTimeOffset.Parse("2027-01-01T00:00:00Z"), DateTimeOffset.Parse("2027-02-01T00:00:00Z")) &&
            browser.State.MoneyFlow!.UnresolvedIn == 50 && browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Snapshot,
            "Previous-month selection was not fixed January with January-only amounts.");
        clock.Set("2027-03-15T12:00:00Z"); await Save(balance, balance - 5);
        held = browser.PendingOperation;
        check(browser.MoneyDashboardStatus(Live()) is { Mode: MoneyDashboardMode.Snapshot, PeriodChanged: false, PendingSavedChanges: true } &&
            !browser.RefreshMoneyDashboard(Live()) && ReferenceEquals(held, browser.PendingOperation), "Historical month auto-moved after new data/month.");
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State.Filter.Range == january && browser.State.MoneyPeriod == MoneyPeriodPreset.PreviousMonth && browser.State.MoneyFlow!.UnresolvedIn == 50,
            "Manual historical refresh silently changed selected month.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.PreviousMonth); await browser.PendingOperation;
        check(browser.State.Filter.Range == new HistoryRange(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), DateTimeOffset.Parse("2027-03-01T00:00:00Z")),
            "Explicit previous-month reselect did not select new previous month.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.Today); await browser.PendingOperation;
        browser.OpenUnresolvedMoneyHistory(browser.State.MoneyFlow!); await browser.PendingOperation;
        check(browser.State.MoneyPeriod is null && !browser.State.UsesDefaultPeriod && browser.State.Filter.UnresolvedMoneyOnly &&
            browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Snapshot, "Unresolved drilldown retained current period following.");
        var pinned = browser.State.Filter.Range;
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.Filter.Range == pinned && browser.State.MoneyPeriod is null && !browser.State.UsesDefaultPeriod &&
            browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Snapshot, "Reset drilldown filters accidentally resumed current period.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisMonth); await browser.PendingOperation;
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var chart = browser.State.MoneyTrend!;
        check(chart.Matches(browser.State.MoneyFlow!) && chart.Points.Sum(p => p.UnresolvedOut) == 5, "Preset chart and summary used different context.");
        browser.OpenMoneyTrendHistory(chart, chart.Points.First(p => p.UnresolvedOut == 5)); await browser.PendingOperation;
        check(browser.State.MoneyPeriod is null && !browser.State.UsesDefaultPeriod && browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Snapshot,
            "Graph interval drilldown retained preset following.");
        clock.Advance(TimeSpan.FromSeconds(3));
        var quantity = await Save(balance, balance + 7);
        var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++sequence), Guid.NewGuid(), 2246,
            CauseActor.Local, gil, 7, 0, quantity.ObservedAt, quantity.MonotonicTicks);
        var matcher = new CharacterCauseMatcher(TimeSpan.TicksPerSecond); matcher.Begin(session); matcher.AddQuantity(quantity); matcher.AddLog(log);
        var receipt = matcher.Advance(quantity.MonotonicTicks + 2 * TimeSpan.TicksPerSecond).Single();
        foreach (var envelope in new[] { new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks,
            "cause-log/v1", JsonSerializer.Serialize(log), [], []), receipt })
            if (writer.TryEnqueue(envelope) != AdmissionResult.Accepted) throw new InvalidOperationException("Synthetic source admission failed.");
        await writer.FlushAsync();
        browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisWeek); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.Sources.Any(row => row.Cause == FlowCause.RouletteBonus && row.Income(true) == 7),
            "Classified source fixture did not prepare source row.");
        browser.OpenMoneyHistory(browser.State.MoneyFlow!, FlowCause.RouletteBonus); await browser.PendingOperation;
        check(browser.State.MoneyPeriod is null && browser.State.Filter.Cause == FlowCause.RouletteBonus && !browser.State.UsesDefaultPeriod,
            "Source drilldown retained preset following.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisWeek); await browser.PendingOperation;
        browser.Refresh(browser.State.Filter with { Confidence = Confidence.Estimated }, false); await browser.PendingOperation;
        check(browser.State.MoneyPeriod is null && browser.MoneyDashboardStatus(Live()).Mode == MoneyDashboardMode.Snapshot,
            "Explicit custom filter retained preset metadata.");
        browser.SetDefaultMonths(6); browser.FollowMoneyDashboard(); await browser.PendingOperation;
        check(browser.State.MoneyPeriod is null && browser.State.UsesDefaultPeriod && browser.State.Filter.Confidence is null &&
            browser.State.Filter.Range == HistoryRange.RecentMonths(clock.GetLocalNow(), 6), "Current-flow return did not honor configured recent months.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.DefaultRecent); await browser.PendingOperation;
        check(browser.State.MoneyPeriod == MoneyPeriodPreset.DefaultRecent && browser.State.UsesDefaultPeriod &&
            browser.State.Filter.Range == HistoryRange.RecentMonths(clock.GetLocalNow(), 6), "Recent-month preset ignored configured months.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.Today);
        var manual = browser.PendingOperation;
        check(!browser.RefreshMoneyDashboard(Live()) && ReferenceEquals(manual, browser.PendingOperation), "Automatic refresh interrupted user period selection."); await manual;
        var old = browser.State.Filter.Range;
        browser.SelectMoneyPeriod((MoneyPeriodPreset)999); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.Filter.Range == old && browser.State.MoneyPeriod == MoneyPeriodPreset.Today,
            "Invalid preset changed applied range or hid error.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.Today); await browser.PendingOperation;
        check(browser.State.Error is null, "Explicit valid period did not recover failed request.");
        clock.Zone = TimeZoneInfo.CreateCustomTimeZone("Synthetic +9", TimeSpan.FromHours(9), "Synthetic", "Synthetic");
        clock.Advance(TimeSpan.FromSeconds(3));
        check(browser.MoneyDashboardStatus(Live()).PeriodChanged && browser.RefreshMoneyDashboard(Live()), "Calendar timezone change kept old today boundary."); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == DateTimeOffset.Parse("2027-03-14T15:00:00Z"), "Same-local-date timezone change did not use new calendar boundary.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.PreviousMonth); await browser.PendingOperation;
        old = browser.State.Filter.Range; clock.Zone = TimeZoneInfo.Utc; clock.Advance(TimeSpan.FromDays(1));
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State.Filter.Range == old && !browser.MoneyDashboardStatus(Live()).PeriodChanged, "Timezone change shifted fixed historical month.");
        var offline = new LedgerBrowser(timeProvider: clock);
        offline.CreateOffline(Path.Combine(root, "money-periods-offline")); await offline.PendingOperation;
        offline.SelectMoneyPeriod(MoneyPeriodPreset.Today); await offline.PendingOperation;
        check(offline.State.Error is null && offline.State.MoneyPeriod == MoneyPeriodPreset.Today &&
            !offline.RefreshMoneyDashboard(Live() with { Path = offline.State.Path, Session = new(Guid.NewGuid(), offline.State.Character) }),
            "Offline preset failed manual selection or became live character data.");
        await offline.StopAsync(); await browser.StopAsync();
        await File.WriteAllTextAsync(Path.Combine(root, "money-periods", "summary.json"), JsonSerializer.Serialize(new
        { Synthetic = true, Final = browser.State.Filter, browser.State.MoneyPeriod, Scope = "Artifact-only period/calendar/controller checks; no game, real DB or visual verification." },
            new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Utc;
        public override TimeZoneInfo LocalTimeZone => Zone;
        public override DateTimeOffset GetUtcNow() => current;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => current.UtcTicks;
        public void Advance(TimeSpan duration) => current += duration;
        public void Set(string value) => current = DateTimeOffset.Parse(value);
    }
}
