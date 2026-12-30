using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyHistoryScenarios
{
    private sealed class Progress(Action<StatisticsExportProgress> report) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => report(value); }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var directory = Path.Combine(root, "money-history");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "ledger.db");
        var character = new CharacterKey(GameRegion.Korea, 9968);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var bag = new LedgerDomain("character", character.ContentId, 0);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var other = new AssetKey(AssetNamespace.EventItem, 1);
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        var range = new HistoryRange(at.AddDays(-1), at.AddDays(5));
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        long sequence = 0;
        ObservationId Save(FlowLeg[] flows, DomainUpdate[]? updates = null)
        {
            var id = new ObservationId(session.Id, "money-history", ++sequence);
            var capture = new CaptureEnvelope(character, id, at, sequence, "offline", "synthetic money navigation",
                updates is null ? [] : [.. updates], [.. flows]);
            if (writer.TryEnqueue(capture) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Money history fixture admission failed.");
            return id;
        }
        FlowLeg Sale(long amount, Confidence confidence = Confidence.Confirmed, bool currency = true, AssetKey? asset = null,
            FlowKind kind = FlowKind.Acquisition, bool verified = true) =>
            new(wallet, asset ?? gil, "sample", currency, kind, amount, confidence, verified, "offline", Cause: FlowCause.NpcSale);
        var confirmed = Save([Sale(100)]);
        var estimated = Save([Sale(20, Confidence.Estimated)]);
        Save([Sale(400, currency: false)]);
        Save([Sale(800, asset: other)]);
        Save([Sale(1600, kind: FlowKind.Conversion)]);
        Save([Sale(3200, verified: false)]);
        await writer.FlushAsync();
        writer.ReportGap(session, [bag], "offline bag gap");
        writer.ReportGap(session, [wallet], "offline wallet gap");
        await writer.FlushAsync();
        var snapshot = await reader.MoneyFlowAsync(range);
        var source = snapshot.History(FlowCause.NpcSale);
        var raw = await reader.HistoryAsync(source);
        var grouped = await reader.ActivitiesAsync(source);
        var browser = new LedgerBrowser();
        browser.Open(path, character, LedgerPurpose.Offline); await browser.PendingOperation;
        browser.Refresh(new(range), false); await browser.PendingOperation;
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var chart = browser.State.MoneyTrend!;
        var selected = chart.Points.Single(p => p.GapRecords > 0);
        browser.OpenMoneyTrendHistory(chart, selected); await browser.PendingOperation;
        var report = new { Synthetic = true, SourceIncome = snapshot.Income(true), SourceRows = raw.Items.Length,
            SourceGroups = grouped.Items.Length, selected.GapRecords, GapRows = browser.State.Rows.Length,
            GapGroups = browser.State.Activities.Length, browser.State.Error };
        await File.WriteAllTextAsync(Path.Combine(directory, "navigation.json"), JsonSerializer.Serialize(report));
        Console.WriteLine(JsonSerializer.Serialize(report));
        check(snapshot.Income(true) == 120 && snapshot.Income(false) == 100 && selected.GapRecords == 1,
            "Money fixture lost body wallet scope.");
        check(raw.Items.Select(r => r.Id).SequenceEqual(new[] { estimated, confirmed }) &&
            grouped.Items.Select(r => r.RootCommit).SequenceEqual(raw.Items.Select(r => r.Commit)), "Money source leaked other units or non-income legs.");
        check(grouped.Items.Sum(r => r.SelectedMoney!.Income(true)) == snapshot.Income(true) &&
            grouped.Items.Sum(r => r.SelectedMoney!.Income(false)) == snapshot.Income(false), "Source amounts did not reconcile.");
        check(raw.Items.Select(r=>r.SelectedMoney).SequenceEqual(grouped.Items.Select(r=>r.SelectedMoney))&&
            raw.Items.All(r=>r.UnresolvedAmount is null)&&
            raw.Items.Single(r=>r.Id==estimated).SelectedMoney==new MoneySourceRow(FlowCause.NpcSale,0,0,20,0)&&
            raw.Items.Single(r=>r.Id==confirmed).SelectedMoney==new MoneySourceRow(FlowCause.NpcSale,100,0,0,0),
            "Raw source included another unit, confidence or unclassified amounts.");
        check((await reader.HistoryAsync(snapshot.History())).Items.All(r=>r.SelectedMoney is null)&&
            (await reader.HistoryAsync(new(range,Cause:FlowCause.NpcSale))).Items.All(r=>r.SelectedMoney is null)&&
            !JsonSerializer.Serialize(raw).Contains(nameof(HistoryItem.SelectedMoney),StringComparison.Ordinal),
            "Presentation-only source contribution appeared in generic query or original JSON.");
        check(browser.State.Rows is [{ Kind: "Gap", QuantityCount: 0, FlowCount: 0 }] &&
            browser.State.Activities is [{ Kind: "Gap", HasGap: true }] && browser.State.Rows[0].Evidence.Contains("wallet gap"),
            "An evidence-only wallet gap did not open, or another location's marker leaked.");
        var gapFilter = browser.State.Filter;
        var gapRoot = browser.State.Rows[0].Commit;
        check(gapFilter == chart.History(selected) && gapFilter.MoneyScope == MoneyHistoryScope.WalletEvidence &&
            gapFilter.ExactAsset == gil && browser.State.Page!.Fence == snapshot.Fence, "Chart click lost wallet identity, range or fence.");
        browser.ExpandActivity(gapRoot); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.ActivityDetail!.Records.Single().Decisions.Single().Contains("wallet gap"),
            "Wallet gap original reason unavailable.");
        check((await reader.HistoryAsync(snapshot.History() with { GapsOnly = true })).Items.Single().Commit == gapRoot &&
            (await reader.ActivitiesAsync(snapshot.History() with { GapsOnly = true })).Items.Single().RootCommit == gapRoot,
            "Wallet gaps-only history lost its location or included other gaps.");
        check((await reader.HistoryAsync(new(range, 1, wallet.ToString(), GapsOnly: true))).Items.IsEmpty,
            "Money navigation changed numeric-only search semantics.");
        var allGil = await reader.HistoryAsync(snapshot.History());
        check(allGil.Items.Length == 5 && allGil.Items.Count(r => r.HasGap) == 1, "All wallet history dropped rejected evidence or included other units.");
        var confirmedOnly = snapshot.History(FlowCause.NpcSale, false);
        var confirmedPage = await reader.HistoryAsync(confirmedOnly);
        check(confirmedPage.Items.Single().Id == confirmed && (await reader.ActivitiesAsync(confirmedOnly)).Items.Single().SelectedMoney ==
            new MoneySourceRow(FlowCause.NpcSale, 100, 0, 0, 0), "Confirmed-only source drill-down included estimates.");
        var dashboard = await reader.DashboardAsync(confirmedOnly);
        check(dashboard.Totals is [{ Acquired: 100, ConversionIn: 0, IsCurrency: true }] && dashboard.UnconfirmedFlows == 0,
            "Confirmed-only dashboard included unrelated legs.");
        var financial = await reader.StatisticsAsync(source, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(financial.Rows is [{ Confirmed.Acquired: 100, Estimated.Acquired: 20, UnresolvedLegs: 0, Confirmed.ConversionIn: 0 }],
            "Source statistics mixed other units, unverified records or conversions.");
        var confirmedStats = await reader.StatisticsAsync(confirmedOnly, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(confirmedStats.Rows.Single().Estimated.Acquired == 0, "Confirmed-only financial sums leaked hidden estimates.");
        browser.Refresh(new(range), false); await browser.PendingOperation;
        browser.OpenMoneyHistory(browser.State.MoneyFlow!, FlowCause.NpcSale, false); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter == confirmedOnly && browser.State.Rows.Single().Id == confirmed,
            "Browser lost confirmed-only selection.");
        var mixed = Save([Sale(5), Sale(3), Sale(15, Confidence.Estimated), Sale(900, currency: false),
            Sale(800, asset: other), Sale(600, kind: FlowKind.Transfer), Sale(700, verified: false),
            Sale(12) with { Kind = FlowKind.Expenditure, IsOutflow = true }, Sale(777) with { Cause = FlowCause.GilObtained }]);
        await writer.FlushAsync();
        var rawPath = Path.Combine(directory, "raw-snapshot.csv");
        browser.Export(rawPath); await browser.PendingOperation;
        var exportedIds = Csv(rawPath).Skip(1).Select(r => long.Parse(r[1])).Distinct().ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new { BrowserRows = browser.State.Rows.Length, ExportedRecords = exportedIds.Length }));
        check(browser.State.Error is null && exportedIds.SequenceEqual(confirmedPage.Items.Select(i => i.Commit)) &&
            browser.State.CsvProgress is null && Csv(rawPath).All(fields => fields.Length == 23),
            "Displayed raw export refreshed its fence or changed the CSV schema.");
        var updated = await reader.MoneyFlowAsync(range);
        check(updated.Income(true) == 920 && updated.Expense(true) == 12 && updated.Sources.Single(row => row.Cause == FlowCause.NpcSale)
            == new MoneySourceRow(FlowCause.NpcSale, 108, 12, 35, 0), "Mixed wallet control amounts changed.");
        foreach (var estimates in new[] { true, false })
        {
            var filter = updated.History(FlowCause.NpcSale, estimates);
            var expected = new MoneySourceRow(FlowCause.NpcSale, 8, 12, estimates ? 15 : 0, 0);
            var first = await reader.HistoryAsync(filter, 1);
            var firstGroup = await reader.ActivitiesAsync(filter, 1);
            var amounts = firstGroup.Items.Single().Amounts;
            check(first.Items.Single().Id == mixed && firstGroup.Items.Single().SelectedMoney == expected &&
                amounts.Length == 3 && amounts.Single(a => a.Asset == other) is {IsCurrency:true, Change:800} &&
                amounts.Single(a => a.Asset == gil && a.IsCurrency == false) is {Change:900, MultipleUnits:true} &&
                amounts.Single(a => a.Asset == gil && a.IsCurrency == true) is {Applied:false, Change:null, MultipleUnits:true},
                "Source contribution used observation confidence, combined units, or discarded simultaneous original amounts.");
            check(first.Items.Single().SelectedMoney==expected&&first.Items[0].Confidence!=Confidence.Confirmed,
                "Raw mixed item/currency original used record-level confidence or included unrelated legs.");
            var detail = await reader.ActivityDetailAsync(firstGroup.Items[0].RootCommit, first.Fence, first.Dataset, first.Revision);
            check(detail.Records.Single().Original!.Flows.Length == 9, "Source filter truncated original legs.");
            var next = await reader.HistoryAsync(filter, 5, first.Next, first.Fence, first.Dataset, first.Revision);
            var nextGroup = await reader.ActivitiesAsync(filter, 5, firstGroup.Next, first.Fence, first.Dataset, first.Revision);
            check(next.Items.Length == (estimates ? 2 : 1) && nextGroup.Items.Select(r => r.RootCommit).SequenceEqual(next.Items.Select(r => r.Commit)) &&
                next.Next is null && nextGroup.Next is null, "A selective source page lost a timestamp tie.");
            check(next.Items.Select(r=>r.SelectedMoney).SequenceEqual(nextGroup.Items.Select(r=>r.SelectedMoney))&&
                first.Items.Concat(next.Items).Sum(r=>r.SelectedMoney!.Income(true))==(estimates?143:108)&&
                first.Items.Concat(next.Items).Sum(r=>r.SelectedMoney!.Expense(true))==12,
                "Raw source page totals do not reconcile by confidence.");
            var totals = await reader.DashboardAsync(filter);
            check(totals.Totals is [{ Acquired: 108, Expended: 12, ConversionIn: 0, ConversionOut: 0 }] &&
                totals.UnconfirmedFlows == (estimates ? 2 : 0), "Mixed source legs polluted filtered totals.");
            var stats = await reader.StatisticsAsync(filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
            check(stats.Rows is [{ Confirmed.Acquired: 108, Confirmed.Expended: 12, TransferLegs: 0, UnresolvedLegs: 0 }] &&
                stats.Rows[0].Estimated.Acquired == (estimates ? 35 : 0), "Mixed source statistics leaked other legs.");
            var file = Path.Combine(directory, $"financial-{estimates}.csv");
            await LedgerDataManagement.ExportStatisticsCsvAsync(reader, filter, stats, file);
            var csv = Csv(file);
            check(csv is [_, { Length: 23 }] && csv[1][13] == "108" && csv[1][14] == "12" && csv[1][17] == (estimates ? "35" : "0"),
                "Financial CSV and source drill-down disagree.");
        }
        check((await reader.ActivitiesAsync(new HistoryFilter(range, 1, wallet.ToString(), Cause: FlowCause.NpcSale))).Items
            .All(row => row.SelectedMoney is null), "Generic history gained a dashboard-only contribution.");
        check((await reader.HistoryAsync(confirmedOnly, fence: confirmedPage.Fence)).Items.Single().Id == confirmed,
            "Old source page admitted a late matching record.");
        browser.Refresh(); await browser.PendingOperation;
        check(browser.State.Filter == confirmedOnly && browser.State.Rows.Length == 2 && browser.State.Rows[0].Id == mixed,
            "Explicit refresh failed to advance the frozen source scope.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var trend = browser.State.MoneyTrend!;
        var empty = trend.Points.First(p => !p.HasEvidence);
        browser.OpenMoneyTrendHistory(trend, empty); await browser.PendingOperation;
        check(browser.State.Error is not null && browser.State.Filter == confirmedOnly,
            "Empty trend interval replaced the active selection.");
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.Filter.MoneyScope is null && browser.State.Filter.ExactAsset is null &&
            browser.State.Filter.ItemId is null, "Show all retained dashboard-only filters.");
        await browser.StopAsync();

        Save([], [new(wallet, 2, true, true, [new(gil, "Gil", true, null, 10)]),
            new(bag, 2, true, false, [new(other, "item", false, null, 3)])]);
        await writer.FlushAsync();
        var partial = await reader.MoneyFlowAsync(range);
        check(partial.GapRecords == 1 && partial.BaselineValues == 1 && partial.LastBalance == 10,
            "An unapplied bag update counted as a wallet gap in the same original.");
        check((await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc)).Points.Sum(p => p.GapRecords) == 1 &&
            (await reader.ActivitiesAsync(partial.History() with { GapsOnly = true })).Items.Single().RootCommit == gapRoot,
            "Mixed-domain gap scope differed between the chart and history.");
        using (var db = SqliteRuntime.Open(path, false))
            LedgerWriter.Write(db, session, [], [new("*", 0, 1, "offline global gap")], null);
        var global = await reader.MoneyFlowAsync(range);
        var gaps = global.History() with { GapsOnly = true };
        var gapRows = await reader.HistoryAsync(gaps);
        check(global.GapRecords == 2 && gapRows.Items.Length == 2 && gapRows.Items.Any(r => r.Evidence.Contains("global gap")) &&
            (await reader.ActivitiesAsync(gaps)).Items.Select(r => r.RootCommit).SequenceEqual(gapRows.Items.Select(r => r.Commit)),
            "Whole-ledger marker was absent from wallet raw or grouped history.");
        var gapsFile = Path.Combine(directory, "wallet-gaps.csv");
        await LedgerDataManagement.ExportCsvAsync(reader, gaps, gapRows, gapsFile);
        check(Csv(gapsFile).Skip(1).Select(line => long.Parse(line[1])).SequenceEqual(gapRows.Items.Select(r => r.Commit)),
            "Empty-amount gap evidence was lost during raw export.");
        var invalid = new[] { source with { MoneyScope = (MoneyHistoryScope)99 }, source with { Cause = null },
            source with { ExactAsset = null }, source with { ExactAsset = other }, source with { Domain = bag.ToString() },
            source with { UnresolvedMoneyOnly = true }, source with { MoneyScope = MoneyHistoryScope.WalletEvidence } };
        foreach (var filter in invalid)
            await Reject(() => reader.HistoryAsync(filter), "Invalid wallet mode or identity accepted.");
        foreach (var fence in new[] { -1, global.Fence + 1 })
        {
            await Reject(() => reader.HistoryAsync(source, fence: fence), "Out-of-range raw fence accepted.");
            await Reject(() => reader.ActivitiesAsync(source, fence: fence), "Out-of-range grouped fence accepted.");
            await Reject(() => reader.StatisticsAsync(source, StatisticsPeriod.Day, TimeZoneInfo.Utc, fence: fence), "Out-of-range flow fence accepted.");
            await Reject(() => reader.QuantityStatisticsAsync(source, StatisticsPeriod.Day, TimeZoneInfo.Utc, fence: fence), "Out-of-range quantity fence accepted.");
        }
        using (var db = SqliteRuntime.Open(path, false))
            foreach (var index in new[] { "ix_cause_parent", "ix_cause_log", "ix_history_gap", "ix_decisions_domain" })
                SqliteRuntime.Execute(db, "DROP INDEX IF EXISTS " + index);
        check((await reader.HistoryAsync(gaps)).Items.SequenceEqual(gapRows.Items) &&
            (await reader.ActivitiesAsync(gaps)).Items.Length == 2, "Legacy indexes changed gap identities.");
        check((await reader.ActivitiesAsync(confirmedOnly)).Items.Sum(r => r.SelectedMoney!.ConfirmedIncome) == 108,
            "Legacy indexes changed source contributions.");
        var legacyRaw=await reader.HistoryAsync(confirmedOnly);
        check(legacyRaw.Items.Sum(i=>i.SelectedMoney!.ConfirmedIncome)==108&&legacyRaw.Items.Sum(i=>i.SelectedMoney!.ConfirmedExpense)==12&&
            legacyRaw.Items.All(i=>i.SelectedMoney!.EstimatedIncome==0),"Missing indexes changed raw contribution role.");
        await CheckExportAsync(directory, check);

        async Task Reject(Func<Task> action, string message)
        {
            try { await action(); }
            catch (ArgumentException) { check(true, message); return; }
            check(false, message);
        }
    }

    private static async Task CheckExportAsync(string folder, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9969);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var path = Path.Combine(folder, "export.db");
        var at = DateTimeOffset.UtcNow.AddMinutes(-2);
        var range = new HistoryRange(at.AddSeconds(-1), at.AddHours(1));
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        const int count = LedgerReader.FilterCandidateLimit + 11;
        HistoryFilter filter; HistoryPage laterPage;
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            void Add(int i)
            {
                if (writer.TryEnqueue(new(character, new(session.Id, "bulk", i), at, i, "offline", "synthetic wallet export", [],
                    [new(wallet, new(AssetNamespace.Item, 1), "Gil", true, FlowKind.Acquisition, i, Confidence.Confirmed, true,
                        "offline", Cause: FlowCause.NpcSale)])) != AdmissionResult.Accepted) throw new InvalidOperationException("Bulk admission failed.");
            }
            for (var i = 1; i <= count; i++) { Add(i); if (i % 500 == 0) await writer.FlushAsync(); }
            await writer.FlushAsync();
            writer.ReportGap(session, [wallet], "offline wallet-only gap"); await writer.FlushAsync();
            var flow = await reader.MoneyFlowAsync(range);
            filter = flow.History(FlowCause.NpcSale, false);
            using (var db = SqliteRuntime.Open(path, true))
                check(LedgerReader.FilterCandidates(db, flow.History(), flow.Fence, true) is null, "Large wallet query truncated the candidate list.");
            check((await reader.ActivitiesAsync(flow.History())).Items[0].Kind == "Gap" &&
                (await reader.HistoryAsync(flow.History() with { GapsOnly = true })).Items.Length == 1, "Unbounded fallback lost a wallet gap.");
            var first = await reader.HistoryAsync(filter);
            laterPage = await reader.HistoryAsync(filter, cursor: first.Next, fence: first.Fence);
            check(first.Items[0].Commit == count && laterPage.Items[0].Commit == count - 200, "Later-page fixture did not advance.");
            check(first.Items.Length==200&&laterPage.Items.Length==200&&first.Items.Concat(laterPage.Items).All(r=>
                r.SelectedMoney==new MoneySourceRow(FlowCause.NpcSale,r.Commit,0,0,0)),
                "Large candidate fallback shifted amounts across timestamp ties.");
            Add(count + 1); await writer.FlushAsync();
            // Both projections must keep following the old fence across every
            // tied timestamp, even though a newer matching row now exists.
            var seen=new HashSet<long>();var pages=0;long allocated=0;
            HistoryCursor? cursor=null;
            do
            {
                if(++pages>25)throw new InvalidOperationException("Unbounded source selection.");
                var raw=await reader.HistoryAsync(filter,cursor:cursor,fence:flow.Fence,dataset:flow.Dataset,revision:flow.Revision);
                var groups=await reader.ActivitiesAsync(filter,cursor:cursor,fence:flow.Fence,dataset:flow.Dataset,revision:flow.Revision);
                check(raw.Items.Length>0&&raw.Next==groups.Next&&raw.Items.Select(i=>i.Commit).SequenceEqual(groups.Items.Select(i=>i.RootCommit))&&
                    raw.Items.Select(i=>i.SelectedMoney).SequenceEqual(groups.Items.Select(i=>i.SelectedMoney))&&
                    raw.Items.All(i=>seen.Add(i.Commit)&&i.SelectedMoney==new MoneySourceRow(FlowCause.NpcSale,i.Commit,0,0,0)),
                    "Frozen source raw/grouped tie, contribution or cursor disagreement at "+pages);
                allocated+=raw.Items.Sum(i=>i.SelectedMoney!.ConfirmedIncome);
                cursor=raw.Next;
            }while(cursor is not null);
            check(seen.Count==count&&pages==(count+199)/200&&allocated==flow.Income(false)&&allocated==(long)count*(count+1)/2,
                "Raw evidence allocation differed from the immutable dashboard total.");
            var current=await reader.HistoryAsync(filter);
            check(current.Items[0].Commit>flow.Fence&&current.Items[0].SelectedMoney?.ConfirmedIncome==count+1,
                "Current raw source failed to pick up later same-timestamp payment.");
            await File.WriteAllTextAsync(Path.Combine(folder,"source-amounts.json"),JsonSerializer.Serialize(new{
                Synthetic=true,Originals=seen.Count,Pages=pages,Allocated=allocated,Total=flow.Income(false),Frozen=flow.Fence,
                Latest=current.Fence,Head=current.Items[0].SelectedMoney,RawAndGroupedMatch=true
            },new JsonSerializerOptions{WriteIndented=true}));
            var output = Path.Combine(folder, "all-pages.csv");
            var notices = new List<StatisticsExportProgress>();
            var rows = await LedgerDataManagement.ExportCsvAsync(reader, filter, laterPage, output, new Progress(notices.Add));
            var records = Csv(output);
            check(rows == count && records.Length == count + 1 && records.Skip(1).Select(r => int.Parse(r[1]))
                .SequenceEqual(Enumerable.Range(1, count).Reverse()), "Frozen raw CSV omitted earlier pages, duplicated ties or included a late commit.");
            check(notices.Count == (count + 199) / 200 && notices[^1].RowsWritten == count &&
                notices.Select(n => n.PagesRead).SequenceEqual(Enumerable.Range(1, notices.Count)), "CSV progress lost or repeated a page.");
            var cancelled = Path.Combine(folder, "cancel.csv");
            using var token = new CancellationTokenSource();
            try
            {
                await LedgerDataManagement.ExportCsvAsync(reader, filter, laterPage, cancelled, new Progress(_ => token.Cancel()), token.Token);
                check(false, "Cancelled export succeeded.");
            }
            catch (OperationCanceledException) { check(!File.Exists(cancelled), "Cancelled CSV published a file."); }
        }
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory);
        var shortFilter = filter with { Range = new(at.AddMinutes(1), range.ToUtc) };
        var shortPage = await reader.HistoryAsync(shortFilter);
        var guarded = Path.Combine(folder, "guarded.csv");
        RestoreResult? restored = null;
        try
        {
            await LedgerDataManagement.ExportCsvAsync(reader, shortFilter, shortPage, guarded,
                new Progress(_ => restored = LedgerDataManagement.RestoreClosedAsync(reader, preview).GetAwaiter().GetResult()));
            check(false, "CSV published after last-page revision change.");
        }
        catch (InvalidOperationException)
        {
            check(restored is not null && File.Exists(restored.PreservedOriginal) && (await reader.HistoryAsync(filter)).Revision != shortPage.Revision &&
                !File.Exists(guarded), "Restore fixture failed before final CSV revision guard.");
        }
        foreach (var stale in new[] { laterPage, laterPage with { Dataset = Guid.NewGuid() } })
        {
            try { await LedgerDataManagement.ExportCsvAsync(reader, filter, stale, guarded); check(false, "Stale CSV snapshot accepted."); }
            catch (InvalidOperationException) { check(!File.Exists(guarded), "Stale CSV published."); }
        }
        check(!Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Interrupted CSV left a partial file.");
    }

    internal static string[][] Csv(string path)
    {
        using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(path);
        parser.SetDelimiters(","); parser.HasFieldsEnclosedInQuotes = true;
        var records = new List<string[]>();
        while (!parser.EndOfData) records.Add(parser.ReadFields()!);
        return records.ToArray();
    }
}
