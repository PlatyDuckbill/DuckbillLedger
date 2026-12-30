using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class RelatedHistoryScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "related-history");
        var path = Path.Combine(folder, "ledger.db");
        var character = new CharacterKey(GameRegion.Korea, 9970);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        var range = new HistoryRange(at.AddDays(-8), at.AddDays(1));
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        long sequence = 0;
        FlowLeg Sale(long quantity, bool currency = true, bool verified = true) =>
            new(wallet, gil, "Gil", currency, FlowKind.Acquisition, quantity, Confidence.Confirmed, verified, "offline", Cause: FlowCause.NpcSale);
        void Save(FlowLeg[] flows, DomainUpdate[]? updates = null)
        {
            if (writer.TryEnqueue(new(character, new(session.Id, "related", ++sequence), at, sequence, "offline",
                "related history", updates is null ? [] : [.. updates], [.. flows])) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Related history fixture rejected.");
        }
        Save([], [new(wallet, 1, true, true, [new(gil, "Gil", true, null, 100)])]);
        Save([Sale(20)], [new(wallet, 1, false, true, [new(gil, "Gil", true, 100, 120)])]);
        Save([Sale(300, false)]);
        Save([Sale(400, verified: false)]);
        await writer.FlushAsync();
        var browser = new LedgerBrowser();
        browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        browser.Refresh(new(range), false); await browser.PendingOperation;
        browser.LoadStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
        browser.LoadQuantityStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
        var displayed = browser.State;
        var financial = displayed.Statistics!;
        var row = financial.Rows.Single(r => r.IsCurrency);
        check(row.Confirmed.Acquired == 20 && row.UnresolvedLegs == 1 && financial.Rows.Single(r => !r.IsCurrency).Confirmed.Acquired == 300,
            "Financial fixture failed.");
        Save([Sale(500)], [new(wallet, 1, false, true, [new(gil, "Gil", true, 120, 620)])]); await writer.FlushAsync();
        var selected = displayed.Filter.ForStatistics(row);
        var previous = browser.PendingOperation;
        check(!browser.TryOpenRelatedHistory(displayed with { }, selected, HistoryOrigin.FinancialStatistics) &&
            !browser.TryOpenRelatedHistory(displayed, selected with { StatisticsFlow = new(true, FlowCause.Unspecified) }, HistoryOrigin.FinancialStatistics) &&
            !browser.TryOpenRelatedHistory(displayed, selected, HistoryOrigin.QuantityStatistics) &&
            !browser.TryReturnFromHistory(displayed) && ReferenceEquals(previous, browser.PendingOperation) && ReferenceEquals(browser.State, displayed),
            "Stale frame or absent row changed the active view.");
        check(browser.TryOpenRelatedHistory(displayed, selected, HistoryOrigin.FinancialStatistics), "Financial selection rejected.");
        await browser.PendingOperation;
        var actual = browser.State;
        check(actual.Error is null && actual.ViewError is null, "Related history failed: " + (actual.Error ?? actual.ViewError));
        var report = new { Synthetic = true, ShownFence = financial.Fence, HistoryFence = actual.Page!.Fence,
            ShownIncome = row.Confirmed.Acquired, ShownUnverified = row.UnresolvedLegs, Returned = actual.Rows.Select(r => r.Commit),
            RelatedIncome = actual.Dashboard!.Totals.Sum(r => r.Acquired), actual.Error };
        Console.WriteLine(JsonSerializer.Serialize(report));
        await File.WriteAllTextAsync(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(report));
        check(report.HistoryFence == report.ShownFence && report.RelatedIncome == report.ShownIncome &&
            actual.Dashboard.UnconfirmedFlows == row.UnresolvedLegs && report.Returned.SequenceEqual([4L, 2L]),
            "Related history changed its fence, unit, or rejected evidence.");
        check(actual.Activities.Select(r => r.RootCommit).SequenceEqual([4L, 2L]) &&
            actual.Activities[0].Causes.IsEmpty && actual.Activities[1].Cause == row.Cause,
            "Grouped scope or unverified cause promotion.");
        check(actual.Filter.Cause is null && !actual.UsesDefaultPeriod && actual.MoneyPeriod is null &&
            actual.HistoryReturn is { Origin: HistoryOrigin.FinancialStatistics } && actual.Statistics is null,
            "Child selection changed the verified cause or retained a prepared statistics page.");
        check((await reader.StatisticsAsync(selected, financial.Period, TimeZoneInfo.Local, fence: financial.Fence)).Rows.Single() == row,
            "Opening identical statistics inside the row changed its amounts.");
        check((await reader.HistoryAsync(selected with { Cause = row.Cause }, fence: financial.Fence)).Items.Select(r => r.Commit).SequenceEqual([2L]),
            "Explicit verified cause filter no longer excludes rejected evidence.");
        var rawFile = Path.Combine(folder, "financial-raw.csv");
        var groupFile = Path.Combine(folder, "financial-grouped.csv");
        await LedgerDataManagement.ExportCsvAsync(reader, selected, actual.Page, rawFile);
        await LedgerDataManagement.ExportActivitiesCsvAsync(reader, selected, actual.ActivitiesPage!, groupFile);
        check(MoneyHistoryScenarios.Csv(rawFile).Skip(1).Select(r => long.Parse(r[1])).Distinct().SequenceEqual([4L, 2L]),
            "Raw CSV changed displayed statistics evidence.");
        check(MoneyHistoryScenarios.Csv(groupFile).Skip(1).All(r => r[2] == "4") &&
            MoneyHistoryScenarios.Csv(groupFile).Skip(1).Select(r => long.Parse(r[3])).Distinct().SequenceEqual([4L, 2L]),
            "Grouped CSV changed displayed statistics evidence.");
        check(!browser.TryReturnFromHistory(displayed) && browser.TryReturnFromHistory(actual), "Return admission mismatch.");
        await browser.PendingOperation;
        var returned = browser.State;
        check(returned.Error is null && ReferenceEquals(returned.Dashboard, displayed.Dashboard) &&
            ReferenceEquals(returned.Statistics, displayed.Statistics) && ReferenceEquals(returned.QuantityStatistics, displayed.QuantityStatistics) &&
            returned.HistoryReturn is null && returned.Filter == displayed.Filter && returned.Rows.SequenceEqual(displayed.Rows) &&
            returned.Dashboard!.Holdings.Single().Quantity == 120 && returned.Page!.Fence == 4, "Return lost frozen source or displayed a new balance.");
        var quantity = returned.QuantityStatistics!.Rows.Single();
        var quantityFilter = returned.Filter.ForQuantities(quantity);
        check(browser.TryOpenRelatedHistory(returned, quantityFilter, HistoryOrigin.QuantityStatistics), "Quantity selection rejected.");
        await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Rows.Select(r => r.Commit).SequenceEqual([2L, 1L]) &&
            browser.State.Activities.Select(r => r.RootCommit).SequenceEqual([2L, 1L]) && browser.State is { Page.Fence: 4, HistoryReturn.Origin: HistoryOrigin.QuantityStatistics },
            "Quantity history included flow-only or newer observations.");
        check(browser.TryReturnFromHistory(browser.State), "Quantity return denied."); await browser.PendingOperation;
        var items = financial.Rows.Single(r => !r.IsCurrency);
        check(browser.TryOpenRelatedHistory(browser.State, displayed.Filter.ForStatistics(items), HistoryOrigin.FinancialStatistics), "Noncurrency selection rejected.");
        await browser.PendingOperation;
        check(browser.State.Rows.Select(r => r.Commit).SequenceEqual([3L]) && browser.State.Dashboard!.Totals.Single() is { IsCurrency: false, Acquired: 300 },
            "Noncurrency selection included same-number currency.");
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State is { HistoryReturn: null, Page.Fence: 5 } && !browser.TryReturnFromHistory(browser.State),
            "Explicit refresh carried a previous navigation token.");
        Save([Sale(15), Sale(40, false), Sale(60) with { Cause = FlowCause.GilObtained }]);
        Save([Sale(23) with { Cause = FlowCause.Unspecified, Confidence = Confidence.Unclassified, Kind = FlowKind.Unknown }]);
        await writer.FlushAsync();
        await writer.DisposeAsync();
        browser.Refresh(new(range), false); await browser.PendingOperation;
        browser.LoadStatistics(StatisticsPeriod.Day); await browser.PendingOperation;
        var mixedPage = browser.State.Statistics!;
        var mixedRow = mixedPage.Rows.Single(r => r.IsCurrency && r.Cause == row.Cause);
        check(mixedRow.Confirmed.Acquired == 535 && mixedRow.UnresolvedLegs == 1, "Mixed observation fixture mismatch.");
        browser.LoadFlowTrend(mixedRow, mixedPage); await browser.PendingOperation;
        var chart = browser.State.FlowTrend!;
        var visible = browser.State.Filter.ForStatistics(chart.Points.Single(p => p.HasRecords).Values);
        var empty = browser.State.Filter.ForStatistics(chart.Points.First(p => !p.HasRecords).Values);
        check(!browser.TryOpenRelatedHistory(browser.State, empty, HistoryOrigin.FinancialStatistics) &&
            browser.TryOpenRelatedHistory(browser.State, visible, HistoryOrigin.FinancialStatistics), "Flow chart admitted an empty bucket or rejected an observed bucket.");
        await browser.PendingOperation;
        check(browser.State.Dashboard!.Totals.Single() is { IsCurrency: true, Acquired: 535 } &&
            browser.State.Rows.Select(r => r.Commit).SequenceEqual([6L, 5L, 4L, 2L]), "Sibling unit/cause changed selected amounts.");
        check(browser.TryReturnFromHistory(browser.State), "Chart return denied."); await browser.PendingOperation;
        check(ReferenceEquals(browser.State.FlowTrend, chart) && ReferenceEquals(browser.State.Statistics, mixedPage), "Flow chart and page were lost.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var moneyView = browser.State;
        var money = moneyView.MoneyFlow!;
        var trend = moneyView.MoneyTrend!;
        check(!browser.TryOpenRelatedHistory(moneyView, money.History(FlowCause.RouletteBonus), HistoryOrigin.Dashboard) &&
            !browser.TryOpenRelatedHistory(moneyView, trend.History(trend.Points.First(p => !p.HasEvidence)), HistoryOrigin.Dashboard),
            "Dashboard admitted an absent source or empty period.");
        foreach (var filter in new[] { money.History(), money.History(row.Cause), money.History(row.Cause, false),
                 money.UnresolvedHistory(), trend.History(trend.Points.Single(p => p.HasEvidence)) })
        {
            check(browser.TryOpenRelatedHistory(browser.State, filter, HistoryOrigin.Dashboard), "Wallet selection rejected.");
            await browser.PendingOperation;
            var view = browser.State;
            check(view is { HistoryReturn.Origin: HistoryOrigin.Dashboard, Error: null, ViewError: null, Page.Fence: 7 } && view.Filter == filter,
                "Wallet drill-down did not retain its filter and snapshot.");
            if (filter.Cause is not null) check(view.Activities.Sum(a => a.SelectedMoney!.ConfirmedIncome) == 535,
                "Wallet selection included a sibling leg.");
            if (filter.UnresolvedMoneyOnly)
            {
                check(view.Rows.Single().Commit == 7, "Unresolved wallet selection included other entries.");
                var unknownStats = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Local);
                var unknownFilter = filter.ForStatistics(unknownStats.Rows.Single());
                check((await reader.HistoryAsync(unknownFilter)).Items.Single().Commit == 7 &&
                    (await reader.ActivitiesAsync(unknownFilter)).Items.Single().RootCommit == 7, "Unresolved statistics selection leaked another cause.");
            }
            check(browser.TryReturnFromHistory(view), "Wallet return denied."); await browser.PendingOperation;
            check(ReferenceEquals(browser.State.MoneyFlow, money) && ReferenceEquals(browser.State.MoneyTrend, trend) &&
                browser.State.Filter == moneyView.Filter && browser.State.HistoryReturn is null, "Return lost wallet graph or period.");
        }
        var location = moneyView.Filter.ForLocation(wallet.ToString());
        check(browser.TryOpenRelatedHistory(browser.State, location, HistoryOrigin.Locations), "Saved location denied.");
        await browser.PendingOperation;
        var locationView = browser.State;
        check(browser.TryOpenRelatedHistory(locationView, money.History(), HistoryOrigin.Dashboard), "Second drill-down denied.");
        await browser.PendingOperation;
        check(browser.State.HistoryReturn?.Filter == location && browser.TryReturnFromHistory(browser.State), "Return point did not replace the previous one.");
        await browser.PendingOperation;
        check(browser.State.Filter == location && browser.State.HistoryReturn is null, "Recursive history return chain was retained.");
        foreach (var invalid in new[] { visible with { ExactAsset = null }, visible with { StatisticsFlow = new(true, (FlowCause)500) },
            visible with { Cause = FlowCause.ItemExchange }, quantityFilter with { ExactAsset = null }, money.History() with { StatisticsFlow = new(false, row.Cause) } })
        {
            try { await reader.HistoryAsync(invalid); check(false, "Invalid row filter admitted."); }
            catch (ArgumentException) { check(true, "Invalid filter rejected."); }
        }
        using (var db = SqliteRuntime.Open(path, false))
            SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS ix_cause_parent");
        check((await reader.HistoryAsync(visible)).Items.Select(r => r.Commit).SequenceEqual([6L, 5L, 4L, 2L]) &&
            (await reader.ActivitiesAsync(visible)).Items.Select(r => r.RootCommit).SequenceEqual([6L, 5L, 4L, 2L]), "Legacy index fallback changed row filters.");
        browser.SelectMoneyPeriod(MoneyPeriodPreset.Last7Days); await browser.PendingOperation;
        check(browser.TryOpenRelatedHistory(browser.State, browser.State.MoneyFlow!.History(row.Cause), HistoryOrigin.Dashboard),
            "Relative period rejected.");
        await browser.PendingOperation;
        check(browser.TryReturnFromHistory(browser.State), "Relative period return denied."); await browser.PendingOperation;
        check(browser.State.MoneyPeriod == MoneyPeriodPreset.Last7Days && !browser.State.UsesDefaultPeriod, "Return cleared relative period mode.");
        check(browser.TryOpenRelatedHistory(browser.State, browser.State.MoneyFlow!.History(row.Cause), HistoryOrigin.Dashboard),
            "Source change fixture rejected.");
        await browser.PendingOperation;
        var beforeSwitch = browser.State;
        browser.CreateOffline(Path.Combine(folder, "second-source")); await browser.PendingOperation;
        check(browser.State is { Error: null, HistoryReturn: null } && browser.State.Character != character &&
            browser.State.Filter == new HistoryFilter(beforeSwitch.Filter.Range) && !browser.TryReturnFromHistory(beforeSwitch),
            "A new ledger inherited another owner's domain, source filters or return point.");
        browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        check(browser.TryOpenRelatedHistory(browser.State, browser.State.MoneyFlow!.History(), HistoryOrigin.Dashboard), "Revision fixture denied.");
        await browser.PendingOperation;
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        browser.PreviewRestore(backup.Directory); await browser.PendingOperation;
        var previewState = browser.State;
        check(previewState.Restore is not null && !browser.TryReturnFromHistory(previewState) && ReferenceEquals(browser.State, previewState),
            "History return mutated a restore preview.");
        browser.ClearRestorePreview();
        var stale = browser.State;
        await LedgerDataManagement.RestoreClosedAsync(reader, previewState.Restore!);
        check(browser.TryReturnFromHistory(stale), "Revision check never started."); await browser.PendingOperation;
        check(browser.State.Error is not null && ReferenceEquals(browser.State.Dashboard, stale.Dashboard) &&
            ReferenceEquals(browser.State.HistoryReturn, stale.HistoryReturn), "Return published records from a different on-disk revision.");
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State is { Error: null, HistoryReturn: null } && browser.State.Dashboard!.Revision != stale.Dashboard!.Revision,
            "Refresh failed to recover after revision change.");
        await browser.StopAsync();
        check(!browser.TryOpenRelatedHistory(browser.State, browser.State.MoneyFlow!.History(), HistoryOrigin.Dashboard),
            "Stopped browser admitted a history navigation.");
    }
}
