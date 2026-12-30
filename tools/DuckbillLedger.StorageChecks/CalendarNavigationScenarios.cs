using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CalendarNavigationScenarios
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public TimeZoneInfo Zone = Calendar();
        public override TimeZoneInfo LocalTimeZone => Zone;
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static TimeZoneInfo Calendar()
    {
        var spring = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1,1,1,2,0,0),3,2,DayOfWeek.Sunday);
        var fall = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1,1,1,2,0,0),11,1,DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(1990,1,1),new DateTime(2030,12,31),
            TimeSpan.FromHours(1),spring,fall);
        return TimeZoneInfo.CreateCustomTimeZone("Offline-Calendar",TimeSpan.FromHours(-5),"Local","Standard","Summer",[rule]);
    }

    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var dir = Path.Combine(root,"calendar-navigation");
        var file = Path.Combine(dir,"ledger.db");
        var owner = new CharacterKey(GameRegion.Korea,9987);
        var wallet = new LedgerDomain("character",owner.ContentId,2000);
        var bag = new LedgerDomain("character",owner.ContentId,0);
        var gil = new AssetKey(AssetNamespace.Item,1);
        var end = new DateTimeOffset(2026,12,8,19,33,17,TimeSpan.Zero).AddTicks(73);
        var clock = new Clock(end);
        var browser = new LedgerBrowser(timeProvider:clock);
        var session = new LedgerSession(Guid.NewGuid(),owner);
        await using var writer = await LedgerWorkspace.OpenAsync(file,session,LedgerPurpose.Offline);
        long seq = 0;
        void Save(DateTimeOffset at, DomainUpdate[] updates, FlowLeg[] flows)
        {
            var id = ++seq;
            if (writer.TryEnqueue(new(owner,new(session.Id,"calendar",id),at,id,"offline","calendar navigation",
                [..updates],[..flows])) != AdmissionResult.Accepted) throw new InvalidOperationException("Calendar fixture rejected.");
        }
        FlowLeg Income(long quantity) => new(wallet,gil,"Gil",true,FlowKind.Acquisition,quantity,
            Confidence.Confirmed,true,"calendar test",Cause:FlowCause.NpcSale);
        void Wallet(DateTimeOffset at, long? before, long after) =>
            Save(at,[new(wallet,1,!before.HasValue,true,[new(gil,"Gil",true,before,after)])],
                before is null ? [] : [Income(after-before.Value), Income(19) with
                { Kind=FlowKind.Unknown, Confidence=Confidence.Unclassified, Cause=FlowCause.Unspecified }]);

        Wallet(end.AddDays(-362),null,50);
        Wallet(end.AddDays(-170),50,100);
        var items = Enumerable.Range(100,427).Select(n => new AssetKey(AssetNamespace.Item,(uint)n)).ToArray();
        Save(end.AddDays(-4),[new(bag,1,true,true,[..items.Select(item=>new BalanceValue(item,"asset",false,null,item.Id))])],
            [..items.Select(item=>Income(item.Id) with { Asset=item, IsCurrency=false, Name="asset", Domain=bag, Cause=FlowCause.ItemObtained })]);
        Wallet(end.AddMinutes(-1),100,239);
        await writer.FlushAsync();

        async Task Done(string context)
        {
            await browser.PendingOperation;
            if (browser.State.Error is { } error) throw new InvalidOperationException($"{context}: {error}");
        }
        static string Snapshot<T>(T value) => JsonSerializer.Serialize(value);
        async Task RoundTrip(HistoryFilter target, HistoryOrigin origin)
        {
            var before = browser.State;
            check(browser.TryOpenRelatedHistory(before,target,origin),"History click rejected from a noninitial page.");
            await Done("open history");
            check(browser.State.HistoryReturn?.Origin == origin && browser.State.Filter == target &&
                browser.TryReturnFromHistory(browser.State),"Cannot return to paginated calendar.");
            await Done("return to calendar");
            var after = browser.State;
            check(ReferenceEquals(after.MoneyTrend,before.MoneyTrend) && ReferenceEquals(after.Statistics,before.Statistics) &&
                ReferenceEquals(after.QuantityStatistics,before.QuantityStatistics) && after.Filter == before.Filter,
                "History lost prior cursor, date boundary or source.");
        }

        try
        {
            browser.Open(file,owner,LedgerPurpose.Offline); await Done("open");
            foreach (var period in new[] { StatisticsPeriod.Day, StatisticsPeriod.Week, StatisticsPeriod.Month })
            {
                var range = new HistoryRange(period switch {
                    StatisticsPeriod.Day => end.AddDays(-350), StatisticsPeriod.Week => end.AddDays(-2450), _ => end.AddMonths(-350) },end);
                clock.Zone = Calendar();
                browser.Refresh(new(range),false); await Done("range");
                var money = browser.State.MoneyFlow!;
                var fence = money.Fence;
                check(browser.TryLoadMoneyTrend(money,period),"Could not load chart.");
                await Done("chart");
                var first = browser.State;
                var chart = first.MoneyTrend!;
                check(chart.WindowToUtc == end && chart.NewerWindowEnds.IsEmpty && chart.Points.Length == 128 &&
                    !browser.TryNextMoneyTrend(first,newer:true) && !browser.TryNextMoneyTrend(first,first:true),
                    "Latest chart accepted future navigation or ignored clipped end.");
                clock.Zone = TimeZoneInfo.Utc;
                if (period == StatisticsPeriod.Day)
                {
                    check(chart.Points.Any(p=>p.ToUtc-p.FromUtc==TimeSpan.FromHours(25)),"DST fall interval absent.");
                    Wallet(end.AddTicks(-1),239,9999);
                    await writer.FlushAsync();
                }
                check(browser.TryNextMoneyTrend(first),"Cannot go back one chart.");
                await Done("middle chart");
                var middle = browser.State.MoneyTrend!;
                check(middle.WindowToUtc==chart.WindowFromUtc && middle.NewerWindowEnds.Peek()==end &&
                    middle.CalendarRules==chart.CalendarRules && !browser.TryNextMoneyTrend(first,newer:true) &&
                    !browser.TryNextMoneyTrend(browser.State with {},newer:true) &&
                    !browser.TryNextMoneyTrend(browser.State,true,true),"Wrong middle chart or admitted a stale frame.");
                if (period == StatisticsPeriod.Day)
                {
                    var source = middle.ForSource(FlowCause.NpcSale,false);
                    var sale = source.Points.Single(p=>p.HasEvidence);
                    check(sale.Amounts.Income(false)==50 && source.NewerWindowEnds.Peek()==end,
                        "A chart source lost the navigation boundary.");
                    await RoundTrip(source.History(sale),HistoryOrigin.Dashboard);
                    await RoundTrip(middle.UnresolvedHistory(middle.Points.Single(p=>p.HasUnresolvedGil()))!,HistoryOrigin.Dashboard);
                }
                check(browser.TryNextMoneyTrend(browser.State),"Cannot reach oldest chart.");
                await Done("old chart");
                var last = browser.State.MoneyTrend!;
                check(last.WindowFromUtc==range.FromUtc && last.WindowToUtc==middle.WindowFromUtc &&
                    last.NewerWindowEnds.Count()==2 && !browser.TryNextMoneyTrend(browser.State) &&
                    browser.TryNextMoneyTrend(browser.State,newer:true),"Oldest chart edge was not symmetric.");
                await Done("newer chart");
                check(Snapshot(browser.State.MoneyTrend)==Snapshot(middle) &&
                    browser.State.MoneyTrend!.NewerWindowEnds.Single()==end &&
                    browser.TryNextMoneyTrend(browser.State,newer:true),"Restored chart changed values or skipped a window.");
                await Done("latest chart step");
                check(Snapshot(browser.State.MoneyTrend)==Snapshot(chart) && browser.State.MoneyTrend!.NewerWindowEnds.IsEmpty &&
                    browser.TryNextMoneyTrend(browser.State),"Last step failed to recover clipped date or pinned amounts.");
                await Done("back to middle");
                check(browser.TryNextMoneyTrend(browser.State,first:true),"Direct latest jump rejected.");
                await Done("jump latest");
                check(Snapshot(browser.State.MoneyTrend)==Snapshot(chart) && !browser.TryNextMoneyTrend(browser.State,newer:true),
                    "Direct jump left a ghost newer window.");

                foreach (var isWallet in new[] {false,true})
                {
                    HistoricalBalancePage Page() => (isWallet ? browser.State.WalletBalances : browser.State.HistoricalBalances)!;
                    bool Move(bool first = false, bool newer = false) =>
                        browser.TryNextHistoricalBalances(browser.State,first,isWallet,newer);
                    clock.Zone = Calendar();
                    check(isWallet ? browser.TryLoadWalletBalances(browser.State,period) :
                        browser.TryLoadHistoricalBalances(browser.State,gil,wallet,period),"Cannot open balances.");
                    await Done("balance");
                    var initial = browser.State;
                    var top = Page();
                    check(top.Fence == fence && top.WindowToUtc == end && top.NewerWindowEnds.IsEmpty && !Move(newer:true)
                        && top.Points[^1].Quantity==(period==StatisticsPeriod.Day?239:9999) &&
                        browser.TryOpenBalanceOriginal(initial,top.Points[^1],isWallet),"Unpinned balance or original link.");
                    await Done("original");
                    clock.Zone = TimeZoneInfo.Utc;
                    check(Move(),"Missing older balances.");
                    await Done("middle balance");
                    var mid = Page();
                    check(mid.WindowToUtc==top.WindowFromUtc && mid.CalendarRules==top.CalendarRules &&
                        mid.NewerWindowEnds.Single()==end && mid.Points[^1]==top.Points[0] &&
                        (isWallet ? browser.State.WalletOriginal : browser.State.BalanceOriginal) is null &&
                        !browser.TryNextHistoricalBalances(initial,wallet:isWallet,newer:true) &&
                        !Move(true,true) && Move(),"Balance window boundary, original or stale click changed.");
                    await Done("oldest balance");
                    var bottom = Page();
                    check(bottom.WindowFromUtc==range.FromUtc && bottom.WindowToUtc==mid.WindowFromUtc &&
                        bottom.NewerWindowEnds.Count()==2 && !Move() && Move(newer:true),
                        "Cannot step back from oldest balance window.");
                    await Done("newer balance");
                    check(Snapshot(Page())==Snapshot(mid) && Page().NewerWindowEnds.Single()==end &&
                        !browser.TryNextHistoricalBalances(browser.State with {},wallet:isWallet,newer:true),
                        "Newer balance changed after timezone switch.");
                    var destination=Path.Combine(dir,$"balances-{period}-{isWallet}.csv");
                    check(browser.TryExportHistoricalBalances(browser.State,destination,isWallet),"Pinned balance export rejected.");
                    await Done("balance export");
                    var rows = MoneyHistoryScenarios.Csv(destination);
                    check(rows.Length == top.Points.Length+mid.Points.Length+bottom.Points.Length-1 &&
                        Page().NewerWindowEnds.Single()==end &&
                        Move(newer:true),"Balance export did not traverse every boundary once.");
                    await Done("latest balance");
                    check(Snapshot(Page())==Snapshot(top) && !Move(newer:true) && Move(),"Lost clipped balance window.");
                    await Done("older balance");
                    check(Move(first:true),"Latest balance jump rejected.");
                    await Done("first balance");
                    check(Snapshot(Page())==Snapshot(top) && Page().NewerWindowEnds.IsEmpty &&
                        (!isWallet || browser.TryCloseWalletBalances(browser.State)),"Latest balance jump kept previous navigation.");
                }
            }

            clock.Zone = Calendar();
            var day = StatisticsPeriod.Day;
            browser.Refresh(new(new(end.AddDays(-350),end)),false); await Done("statistics range");
            foreach (var quantities in new[] {false,true})
            {
                clock.Zone = Calendar();
                check(browser.TryLoadStatistics(browser.State.Dashboard!,day,quantities),"Initial statistics rejected.");
                await Done("load statistics");
                bool Move(StatisticsMove direction) => browser.TryMoveStatistics(browser.State,quantities,direction);
                string Data() => quantities ? Snapshot(browser.State.QuantityStatistics) : Snapshot(browser.State.Statistics);
                int Number() => quantities ? browser.State.QuantityStatistics!.Trail.Number : browser.State.Statistics!.Trail.Number;
                DateTimeOffset End() => quantities ? browser.State.QuantityStatistics!.WindowToUtc : browser.State.Statistics!.WindowToUtc;
                int Rows() => quantities ? browser.State.QuantityStatistics!.Rows.Length : browser.State.Statistics!.Rows.Length;
                var latest = browser.State;
                check(Rows()==200 && Number()==1 && !Move(StatisticsMove.Previous) && !Move((StatisticsMove)999) &&
                    !browser.TryMoveStatistics(latest with {},quantities,StatisticsMove.Next),
                    "Initial statistics page accepted stale or invalid navigation.");
                var pages = new List<string> {Data()};
                var total = Rows();
                clock.Zone = TimeZoneInfo.Utc;
                if (!quantities)
                {
                    Wallet(end,9999,11000);
                    Save(end.AddSeconds(-30),[],[Income(3333)]);
                    await writer.FlushAsync();
                }
                for (int index=2; index<=5; index++)
                {
                    check(Move(StatisticsMove.Next),"Page continuation rejected.");
                    await Done("next statistics");
                    pages.Add(Data());
                    total += Rows();
                    check(Number()==index && (index<4 ? End()==end : End()<end) &&
                        !browser.TryMoveStatistics(latest,quantities,StatisticsMove.First),
                        "Wrong continuation cursor, end boundary or admission.");
                    if (index==3)
                    {
                        var state = browser.State;
                        var target = quantities ? state.Filter.ForQuantities(state.QuantityStatistics!.Rows[0]) :
                            state.Filter.ForStatistics(state.Statistics!.Rows[0]);
                        await RoundTrip(target,quantities ? HistoryOrigin.QuantityStatistics : HistoryOrigin.FinancialStatistics);
                    }
                }
                check(Rows()==0 && !Move(StatisticsMove.Next),"Empty oldest calendar page crossed range.");
                for (int index=4;index>=1;index--)
                {
                    check(Move(StatisticsMove.Previous),"Previous statistics page rejected.");
                    await Done("previous statistics");
                    check(Number()==index && Data()==pages[index-1],"Previous page lost rows, cursor or pinned zone.");
                    if (index==3)
                    {
                        var export = Path.Combine(dir,$"statistics-{quantities}.csv");
                        check(!browser.TryExportStatistics(latest,quantities,export) &&
                            !browser.TryExportStatistics(browser.State,quantities," ") &&
                            browser.TryExportStatistics(browser.State,quantities,export),
                            "Statistics export accepted a stale frame or rejected this page.");
                        await Done("export statistics");
                        check(MoneyHistoryScenarios.Csv(export).Length==total+1 && Number()==index && Data()==pages[index-1],
                            "Export from a continuation wrote a partial range or moved the current page.");
                    }
                    if (index==2 && !quantities)
                    {
                        var p=browser.State.Statistics!;
                        check(!browser.TryLoadFlowTrend(latest,p.Rows[0]) && !browser.TryLoadFlowTrend(browser.State,p.Rows[0] with {}) &&
                            browser.TryLoadFlowTrend(browser.State,p.Rows[0]),"Old or copied row opened a flow trend.");
                        await Done("selected trend");
                        check(browser.State.FlowTrend is not null,"Previous page could not load row trend.");
                    }
                }
                check(browser.State.FlowTrend is null && !Move(StatisticsMove.Previous) &&
                    Move(StatisticsMove.Next),"Previous retained unrelated trend or underflowed.");
                await Done("next again");
                check(Data()==pages[1] && Move(StatisticsMove.First),"Revisiting second cursor changed data.");
                await Done("reset pages");
                check(Data()==pages[0] && Number()==1 && !Move(StatisticsMove.Previous),
                    "First did not fully reset the cursor trail.");
                check(Move(StatisticsMove.Next),"Page before period switch unavailable.");
                await Done("second cursor");
                check(browser.TryLoadStatistics(browser.State.Dashboard!,StatisticsPeriod.Week,quantities),"Period switch rejected.");
                await Done("change period");
                check(Number()==1 && !Move(StatisticsMove.Previous),"New period inherited an old cursor.");
            }
        }
        finally { await browser.StopAsync(); }
        await File.WriteAllTextAsync(Path.Combine(dir,"summary.json"),JsonSerializer.Serialize(new {
            Synthetic=true, Periods=Enum.GetNames<StatisticsPeriod>(), Assets=items.Length,
            ClippedEnd=end, WalletAndGenericExports=Directory.GetFiles(dir,"balances-*.csv").Length,
            Tables=Directory.GetFiles(dir,"statistics-*.csv").Length,
            Scope="Frozen queries, DST, 3 chart windows, 5 statistics pages, late saves, original and history navigation."
        }));
    }
}
