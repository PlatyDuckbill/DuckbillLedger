using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class HistoryWindowScenarios
{
    public static async Task RunAsync(string path, CharacterKey character, Action<bool, string> check)
    {
        var browser = new LedgerBrowser();
        browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
        browser.Refresh(all, false); await browser.PendingOperation;
        try
        {
            foreach (var raw in new[] { false, true })
            {
                var first = browser.State;
                var firstIds = raw ? first.Rows.Select(r => r.Commit).ToArray() : first.Activities.Select(r => r.RootCommit).ToArray();
                for (var i = 0; i < 9; i++) { if (raw) browser.NextPage(); else browser.NextActivities(); await browser.PendingOperation; }
                var full = browser.State;
                check(full.Error is null && (raw ? full.Rows.Length : full.Activities.Length) == LedgerBrowser.MaximumHistoryRows,
                    "History did not reach its bounded 2000-row window.");
                if (raw) browser.NextPage(); else browser.NextActivities(); await browser.PendingOperation;
                check((raw ? browser.State.Rows.Length : browser.State.Activities.Length) == LedgerBrowser.MaximumHistoryRows,
                    "Ordinary append exceeded the history row bound.");
                var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
                var expected = raw
                    ? (await reader.HistoryAsync(all, cursor: full.Page!.Next, fence: full.Page.Fence, dataset: full.Page.Dataset, revision: full.Page.Revision)).Items.Select(r => r.Commit).ToArray()
                    : (await reader.ActivitiesAsync(all, cursor: full.ActivitiesPage!.Next, fence: full.ActivitiesPage.Fence, dataset: full.ActivitiesPage.Dataset, revision: full.ActivitiesPage.Revision)).Items.Select(r => r.RootCommit).ToArray();
                if (raw) browser.NextPage(true); else browser.NextActivities(true); await browser.PendingOperation;
                var advanced = browser.State;
                var ids = raw ? advanced.Rows.Select(r => r.Commit).ToArray() : advanced.Activities.Select(r => r.RootCommit).ToArray();
                check(advanced.Error is null && ids.SequenceEqual(expected) && (raw ? advanced.RawHistoryOffset : advanced.ActivityHistoryOffset) == 2000,
                    "New history window skipped or duplicated a cursor boundary.");
                check(raw ? advanced.Page!.Fence == full.Page!.Fence && advanced.Page.Revision == full.Page.Revision
                    : advanced.ActivitiesPage!.Fence == full.ActivitiesPage!.Fence && advanced.ActivitiesPage.Revision == full.ActivitiesPage.Revision,
                    "Continuing history changed its saved snapshot.");
                if (raw) browser.Expand(ids[0]); else browser.ExpandActivity(ids[0]); await browser.PendingOperation;
                check(raw ? browser.State.Detail?.Item.Commit == ids[0] : browser.State.ActivityDetail?.RootCommit == ids[0],
                    "Detail expansion failed after advancing beyond 2000 rows.");
                browser.FirstHistoryPage(raw); await browser.PendingOperation;
                check(browser.State.Error is null && (raw ? browser.State.RawHistoryOffset : browser.State.ActivityHistoryOffset) == 0 &&
                    (raw ? browser.State.Rows.Select(r => r.Commit) : browser.State.Activities.Select(r => r.RootCommit)).SequenceEqual(firstIds),
                    "First-page navigation lost the original frozen beginning.");
            }
            browser.NextActivities(true); await browser.PendingOperation;
            browser.NextPage(true); await browser.PendingOperation;
            check(browser.State.RawHistoryOffset == 200 && browser.State.ActivityHistoryOffset == 200,
                "Raw and grouped history offsets did not stay independent.");
            browser.ResetFilters(); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.RawHistoryOffset == 0 && browser.State.ActivityHistoryOffset == 0 && browser.State.Detail is null && browser.State.ActivityDetail is null,
                "Filter reload retained old history window/detail state.");
            browser.NextActivities(true); await browser.PendingOperation;
            browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.RawHistoryOffset == 0 && browser.State.ActivityHistoryOffset == 0,
                "Opening a saved database retained another history window offset.");
        }
        finally { await browser.StopAsync(); }
        Console.WriteLine("Bounded raw/grouped history continuation, cursor boundary and first-page navigation passed.");
    }
}
