using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class BrowserPeriodScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new ManualClock(now.AddHours(-1));
        var browser = new LedgerBrowser(timeProvider: clock);
        var startupEnd = browser.State.Filter.Range.ToUtc;
        clock.Advance(TimeSpan.FromHours(1));
        browser.CreateOffline(Path.Combine(root, "aged-browser")); await browser.PendingOperation;
        var initial = browser.State;
        check(initial.Error is null && initial.Rows.Length == 8 && initial.Filter.Range.ToUtc > startupEnd,
            "Default period stayed frozen at plugin startup and hid a later offline fixture.");
        check(initial.Dashboard!.Totals.Single(t => t.Asset.Id == 1).Acquired == 100 &&
            initial.Dashboard.Totals.Single(t => t.Asset.Id == 1).Expended == 50 &&
            initial.Dashboard.UnconfirmedFlows == 2 && initial.Dashboard.UnverifiedUpdates == 1,
            "Delayed fixture opening did not expose expected totals and unresolved evidence.");
        check(initial.Filter.Range == HistoryRange.RecentMonths(clock.GetLocalNow()) && initial.UsesDefaultPeriod,
            "Initial query did not resolve the default calendar period at query time.");
        clock.Advance(TimeSpan.FromDays(2));
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State.Filter.Range == HistoryRange.RecentMonths(clock.GetLocalNow()), "Default refresh retained an old upper bound.");
        browser.Refresh(browser.State.Filter with { ItemId = 1 }, useDefaultPeriod: browser.State.UsesDefaultPeriod);
        await browser.PendingOperation;
        check(browser.State.UsesDefaultPeriod && browser.State.Filter.ItemId == 1, "Item refinement disabled the relative default period.");
        var fixedRange = new HistoryRange(now.AddMinutes(-11), now.AddMinutes(-9));
        browser.Refresh(new(fixedRange)); await browser.PendingOperation;
        check(!browser.State.UsesDefaultPeriod && browser.State.Filter.Range == fixedRange && browser.State.Rows.Length == 8,
            "Custom period did not remain explicit.");
        clock.Advance(TimeSpan.FromDays(10)); browser.SetDefaultMonths(6);
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State.Filter.Range == fixedRange, "Refresh/default preference change overwrote a custom period.");
        browser.Open(initial.Path!, initial.Character, initial.Purpose); await browser.PendingOperation;
        check(browser.State.Filter.Range == fixedRange, "Reopening a saved DB overwrote a custom period.");
        browser.Refresh(useDefaultPeriod: true); await browser.PendingOperation;
        check(browser.State.Filter.Range == HistoryRange.RecentMonths(clock.GetLocalNow(), 6) && browser.State.UsesDefaultPeriod,
            "Explicit default selection did not use the saved month preference and current query time.");
        var restricted = browser.State.Filter with
        { ItemId = 1, Domain = "character:fffffffffffffffe:0", Confidence = Confidence.Estimated, GapsOnly = true };
        browser.Refresh(restricted, useDefaultPeriod: true); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter == restricted, "Reset setup did not apply every narrowing condition.");
        clock.Advance(TimeSpan.FromHours(1));
        browser.ResetFilters(); await browser.PendingOperation;
        var reset = browser.State;
        check(reset.Error is null && reset.Filter == new HistoryFilter(HistoryRange.RecentMonths(clock.GetLocalNow(), 6)) && reset.UsesDefaultPeriod,
            "Show all did not clear all conditions while retaining the relative period mode.");
        check(reset.Path == initial.Path && reset.Character == initial.Character && reset.Purpose == initial.Purpose &&
            reset.Rows.Length == 8 && reset.Activities.Length == 8 && reset.Dashboard!.Totals.Length == initial.Dashboard.Totals.Length,
            "Show all changed the data source or failed to restore raw/grouped/dashboard results.");
        browser.Expand(reset.Rows[0].Commit); await browser.PendingOperation;
        browser.ExpandActivity(reset.Activities[0].RootCommit); await browser.PendingOperation;
        var hadDetails = browser.State.Detail is not null && browser.State.ActivityDetail is not null;
        browser.ResetFilters(); await browser.PendingOperation;
        check(hadDetails && browser.State.Error is null && browser.State.Detail is null && browser.State.ActivityDetail is null && browser.State.Rows.Length == 8,
            "Show all retained stale raw/grouped details or lost results.");
        browser.Refresh(new(fixedRange, ItemId: 1, Confidence: Confidence.Confirmed, GapsOnly: true)); await browser.PendingOperation;
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter == new HistoryFilter(fixedRange) && !browser.State.UsesDefaultPeriod &&
            browser.State.Rows.Length == 8 && browser.State.Detail is null && browser.State.ActivityDetail is null,
            "Show all changed the custom period or retained narrowed results/details.");
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.Filter == new HistoryFilter(fixedRange) && browser.State.Rows.Length == 8,
            "Repeated show all changed the applied custom period or results.");
        browser.Refresh(new(fixedRange, ItemId: 1));
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter == new HistoryFilter(fixedRange) && browser.State.Rows.Length == 8,
            "An overlapping related-history query replaced show all with stale narrowed results.");
        await browser.StopAsync();
        var unopened = new LedgerBrowser(timeProvider: clock);
        unopened.Refresh(new(fixedRange, ItemId: 1, GapsOnly: true)); await unopened.PendingOperation;
        unopened.ResetFilters(); await unopened.PendingOperation;
        check(unopened.State.Error is null && unopened.State.Path is null && unopened.State.Filter == new HistoryFilter(fixedRange),
            "Show all failed without an open database.");
        await unopened.StopAsync();
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current.ToUniversalTime();
        public void Advance(TimeSpan duration) => current += duration;
    }
}
