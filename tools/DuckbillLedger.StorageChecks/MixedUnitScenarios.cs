using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MixedUnitScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "mixed-units");
        var path = Path.Combine(folder, "ledger.db");
        var owner = new CharacterKey(GameRegion.Korea, 9972);
        var session = new LedgerSession(Guid.NewGuid(), owner);
        var wallet = new LedgerDomain("character", owner.ContentId, 2000);
        var bag = new LedgerDomain("character", owner.ContentId, 0);
        var key = new AssetKey(AssetNamespace.Item, 1);
        var at = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var all = new HistoryFilter(new(at, at.AddMinutes(1)));
        var reader = new LedgerReader(path, owner, LedgerPurpose.Offline);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        long sequence = 0;
        void Save(DomainUpdate[] values, FlowLeg[] legs)
        {
            if (writer.TryEnqueue(new(owner, new(session.Id, "mixed-units", ++sequence), at.AddSeconds(sequence), sequence,
                "synthetic", "Two units on one full key", [..values], [..legs])) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Mixed-unit observation rejected by fixture.");
        }
        DomainUpdate Change(bool currency, long? before, long after) => new(currency ? wallet : bag, 1, before is null, true,
            [new(key, currency ? "Gil" : "Item", currency, before, after)]);
        FlowLeg Gain(bool currency, long quantity) => new(currency ? wallet : bag, key, currency ? "Gil" : "Item", currency,
            FlowKind.Acquisition, quantity, Confidence.Confirmed, true, "synthetic", Cause: FlowCause.NpcSale);
        Save([Change(true, null, 100), Change(false, null, 7)], []);
        Save([Change(true, 100, 120), Change(false, 7, 4)], []);
        Save([], [Gain(true, 20), Gain(false, 3) with { Kind = FlowKind.Expenditure, IsOutflow = true }]);
        await writer.FlushAsync();
        var snapshot = await reader.DashboardAsync(all);
        var totals = LedgerViews.Holdings(snapshot);
        var grouped = await reader.ActivitiesAsync(all);
        var quantities = await reader.QuantityStatisticsAsync(all, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        var money = await reader.MoneyFlowAsync(all.Range);
        var report = new { Synthetic = true, money.LastBalance, money.ObservedNet,
            Holdings = totals.Select(t => new { t.IsCurrency, t.KnownQuantity }),
            Groups = grouped.Items.Select(g => new { g.RootCommit, Values = g.Amounts.Select(a => new { a.IsCurrency, a.Change, a.StartingQuantity }) }),
            Statistics = quantities.Rows.Select(q => new { q.IsCurrency, q.ObservedNet, q.ComparedValues, q.SeparateUnits }) };
        Console.WriteLine(JsonSerializer.Serialize(report));
        await File.WriteAllTextAsync(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(report));
        check(money.LastBalance == 120 && money.ObservedNet == 20 && snapshot.Totals.Length == 2, "Synthetic unit controls failed.");
        check(totals is [{IsCurrency: true, KnownQuantity: 120}, {IsCurrency: false, KnownQuantity: 4}] &&
            totals.All(t => t.Locations.Length == 1 && t.Locations[0].IsCurrency == t.IsCurrency && !t.Incomplete),
            "Incompatible quantities merged into one holding.");
        check(grouped.Items.Single(a => a.RootCommit == 1).Amounts is
            [{IsCurrency: true, StartingQuantity: 100, Change: null}, {IsCurrency: false, StartingQuantity: 7, Change: null}],
            "Baselines were combined or counted as a change.");
        foreach (var rootCommit in new[] {2L, 3L})
        {
            var values = grouped.Items.Single(a => a.RootCommit == rootCommit).Amounts;
            check(values is [{IsCurrency:true, Change:20}, {IsCurrency:false, Change:-3}] &&
                values.All(v => v.MultipleUnits && v.LabelsComplete && v.FromQuantity == (rootCommit == 2)),
                "Activity combined independent units or changed the evidence type.");
        }
        check(quantities.Rows is [{IsCurrency:null, ObservedNet:null, ComparedValues:2, BaselineValues:2,
            SeparateUnits:{Currency:20, Items:-3, Unlabeled:null}}], "Quantity statistics invented a mixed-unit net.");
        var original = await reader.DetailAsync(2);
        check(original.Original!.Updates.Select(u => u.Values.Single().IsCurrency).SequenceEqual([true, false]),
            "Mixed-unit presentation changed the underlying detail.");
        var csv = Path.Combine(folder, "mixed.csv");
        var activityCsv = Path.Combine(folder, "activities.csv");
        await LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, all, quantities, csv);
        await LedgerDataManagement.ExportActivitiesCsvAsync(reader, all, grouped, activityCsv);
        var lines = MoneyHistoryScenarios.Csv(csv).ToArray();
        check(lines.Length == 2 && lines.All(r => r.Length == 19) && lines[1][11] == "" && lines[1][12] == "" &&
            lines[1][13] == "2" && lines[1][14] == "2", "Quantity CSV inferred a mixed net, unit or incorrect counts.");
        var activityLines = MoneyHistoryScenarios.Csv(activityCsv).Skip(1).ToArray();
        check(activityLines.Length == 6 && activityLines.All(r => r.Length == 24) &&
            activityLines.Where(r => r[3] != "1").All(r => r[14] == "1" ? r[15] == "20" : r[14] == "0" && r[15] == "-3"),
            "Grouped export combined units or lost the per-unit changes.");

        Save([], [Gain(true, 5)]);
        Save([], [Gain(false, 3)]);
        Save([Change(true, 120, 125)], []);
        Save([Change(false, 4, 7)], []);
        Save([Change(true, 125, 127), Change(false, 7, 5)], []);
        Save([Change(true, 127, 127), Change(false, 5, 5)], []);
        Save([], [Gain(false, 50) with { QuantityVerified = false }]);
        await writer.FlushAsync();
        var numeric = all with { ItemId = key.Id };
        var exact = numeric with { ExactAsset = key };
        check((await reader.HistoryAsync(numeric)).Items.Length == 10 && (await reader.HistoryAsync(exact)).Items.Length == 10,
            "A numeric or unit-free identity search discarded one unit.");
        var compared = await reader.QuantityStatisticsAsync(exact, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(compared.Rows.Single() is {ComparedValues:8, ObservedNet:null, SeparateUnits:{Currency:27, Items:-2}},
            "Full quantity comparison or separated subtotals were incorrect.");
        var latest = (await reader.ActivitiesAsync(exact)).Items;
        check(latest.Single(a => a.RootCommit == 8).Amounts is [{Change:2},{Change:-2}] &&
            latest.Single(a => a.RootCommit == 9).Amounts is [{Change:0, IsCurrency:null, LabelsComplete:false}],
            "Opposing nonzero units disappeared or a real zero was lost.");

        var browser = new LedgerBrowser();
        browser.Open(path, owner, LedgerPurpose.Offline); await browser.PendingOperation;
        browser.Refresh(all, false); await browser.PendingOperation;
        foreach (var unit in new[] {true, false})
        {
            var selected = all.ForAsset(key, unit);
            var expected = unit ? new long[] {9,8,6,4,3,2,1} : [10,9,8,7,5,3,2,1];
            long net = unit ? 27 : -2, acquired = unit ? 25 : 3, spent = unit ? 0 : 3;
            var raw = await reader.HistoryAsync(selected);
            var activities = await reader.ActivitiesAsync(selected);
            var view = await reader.DashboardAsync(selected);
            check(raw.Items.Select(r => r.Commit).SequenceEqual(expected) && activities.Items.Select(r => r.RootCommit).SequenceEqual(expected),
                "Selected unit diverged in raw or grouped history.");
            check(activities.Items.Single(r => r.RootCommit == 2).Amounts.Length == 2 &&
                activities.Items.Single(r => r.RootCommit == 3).Amounts.Length == 2, "Related history cropped a simultaneous change.");
            check(view.Holdings.Single().Quantity == (unit ? 127 : 5) && view.Holdings.Single().IsCurrency == unit &&
                view.Totals.Single().IsCurrency == unit && view.Totals.Single().Acquired == acquired &&
                view.Totals.Single().Expended == spent && view.UnconfirmedFlows == (unit ? 0 : 1), "Unit dashboard counted other units.");
            var oppositeDomain = selected.ForLocation((unit ? bag : wallet).ToString());
            check((await reader.HistoryAsync(oppositeDomain)).Items.IsEmpty && (await reader.ActivitiesAsync(oppositeDomain)).Items.IsEmpty,
                "Crossed the location and unit of two different legs.");
            var classified = selected with { Cause = FlowCause.NpcSale };
            check((await reader.HistoryAsync(classified)).Items.Select(r => r.Commit).SequenceEqual([unit ? 4L : 5L, 3L]),
                "Classified history borrowed a cause or included rejected evidence.");
            var quantityOnly = selected.ForQuantities(compared.Rows.Single());
            check((await reader.HistoryAsync(quantityOnly)).Items.Select(r => r.Commit).SequenceEqual([9L,8L,unit ? 6L : 7L,2L,1L]),
                "Quantity drill-down did not preserve the selected unit.");
            foreach (var period in Enum.GetValues<StatisticsPeriod>())
            {
                var selectedQuantities = await reader.QuantityStatisticsAsync(selected, period, TimeZoneInfo.Utc);
                var row = selectedQuantities.Rows.Single();
                check(row.ObservedNet == net && row.IsCurrency == unit && row.SeparateUnits is null && row.ComparedValues == 4 &&
                    row.BaselineValues == 1 && row.Domains == 1, "Quantity bucket was not limited to one unit.");
                var financial = (await reader.StatisticsAsync(selected, period, TimeZoneInfo.Utc)).Rows.Single();
                check(financial.IsCurrency == unit && financial.Confirmed.Acquired == acquired &&
                    financial.Confirmed.Expended == spent && financial.UnresolvedLegs == (unit ? 0 : 1),
                    "Financial bucket mixed its selected unit.");
                var quantityFile = Path.Combine(folder, $"{unit}-{period}.csv");
                await LedgerDataManagement.ExportQuantityStatisticsCsvAsync(reader, selected, selectedQuantities, quantityFile);
                var data = MoneyHistoryScenarios.Csv(quantityFile).Skip(1).Single();
                check(data.Length == 19 && data[11] == (unit ? "1" : "0") && data[12] == (unit ? "27" : "-2"),
                    "One-unit quantity CSV changed the label, schema or value.");
            }
            var displayed = browser.State;
            check(!browser.TryOpenRelatedHistory(displayed, exact, HistoryOrigin.Assets), "A unit-free request matched an individual row.");
            var origin = unit ? HistoryOrigin.Assets : HistoryOrigin.Dashboard;
            check(browser.TryOpenRelatedHistory(displayed, selected, origin), "Displayed asset row rejected.");
            await browser.PendingOperation;
            var child = browser.State;
            check(child.Error is null && child.Filter == selected && child.Rows.Select(r => r.Commit).SequenceEqual(expected) &&
                child.AssetTotals.Single().IsCurrency == unit && child.HistoryReturn?.Origin == origin, "Asset navigation changed unit.");
            check(browser.TryReturnFromHistory(child), "Return to mixed units rejected.");
            await browser.PendingOperation;
            check(browser.State.Filter == all && browser.State.AssetTotals.Length == 2, "Returning kept a child unit restriction.");
        }
        await browser.StopAsync();
        foreach (var invalid in new[] {numeric with {AssetCurrency=true}, money.History() with {AssetCurrency=false},
            money.UnresolvedHistory() with {AssetCurrency=true}, all.ForAsset(key,true) with {StatisticsFlow=new(false,FlowCause.NpcSale)}})
        {
            try { await reader.HistoryAsync(invalid); check(false, "Contradictory or incomplete unit scope accepted."); }
            catch (ArgumentException) { check(true, "Conflicting unit selection rejected."); }
        }
        Save([Change(false, 5, 55) with { Verified = false }], []);
        await writer.FlushAsync();
        check((await reader.DashboardAsync(all.ForAsset(key, false))).UnverifiedUpdates == 1 &&
            (await reader.DashboardAsync(all.ForAsset(key, true))).UnverifiedUpdates == 0, "Rejected update counted against a different unit.");
        check((await reader.MoneyFlowAsync(all.Range)) is {LastBalance:127, ObservedNet:27} latestMoney &&
            latestMoney.Income(false) == 25 && latestMoney.Expense(false) == 0 && latestMoney.UnexplainedNet(false) == 2,
            "Mixed activities changed the independent wallet.");
    }
}
