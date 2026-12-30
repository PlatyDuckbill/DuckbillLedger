using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyComparisonScenarios
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9877);
    private static readonly LedgerDomain Wallet = new("character", Character.ContentId, 2000);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = new(2026,3,31,12,15,0,TimeSpan.Zero);
    private const FlowCause Sale=FlowCause.NpcSale, Purchase=FlowCause.NpcPurchase, Reward=FlowCause.RouletteBonus;
    private const MoneyComparisonMetric Income=MoneyComparisonMetric.Income, Expense=MoneyComparisonMetric.Expense, Net=MoneyComparisonMetric.Net;

    private static void Dates(Action<bool,string> check)
    {
        void Expect(MoneyPeriodPreset preset,string utc,TimeZoneInfo zone,string start,string end,MoneyComparisonBasis rule)
        {
            var range=MoneyPeriods.Range(preset,DateTimeOffset.Parse(utc),zone);
            var pair=MoneyComparisonPeriods.From(range,preset,zone);
            check(pair is not null && pair.Basis==rule && pair.Current==range &&
                pair.Previous==new HistoryRange(DateTimeOffset.Parse(start),DateTimeOffset.Parse(end)) &&
                pair.Previous.ToUtc<=range.FromUtc, "Wrong previous period: "+utc+" / "+preset+" in "+zone.Id+" got "+pair);
        }
        var seoul=TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
        var ny=TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Expect(MoneyPeriodPreset.Today,"2026-01-01T05:30:00Z",seoul,"2025-12-30T15:00:00Z","2025-12-31T05:30:00Z",MoneyComparisonBasis.PreviousDay);
        Expect(MoneyPeriodPreset.ThisWeek,"2026-01-01T05:30:00Z",seoul,"2025-12-21T15:00:00Z","2025-12-25T05:30:00Z",MoneyComparisonBasis.PreviousWeek);
        Expect(MoneyPeriodPreset.Today,"2026-03-08T16:00:00Z",ny,"2026-03-07T05:00:00Z","2026-03-07T17:00:00Z",MoneyComparisonBasis.PreviousDay);
        Expect(MoneyPeriodPreset.Today,"2026-03-09T06:30:00Z",ny,"2026-03-08T05:00:00Z","2026-03-08T07:00:00Z",MoneyComparisonBasis.PreviousDay);
        Expect(MoneyPeriodPreset.Today,"2026-11-02T06:30:00Z",ny,"2026-11-01T04:00:00Z","2026-11-01T05:30:00Z",MoneyComparisonBasis.PreviousDay);
        Expect(MoneyPeriodPreset.ThisWeek,"2026-03-15T16:00:00Z",ny,"2026-03-02T05:00:00Z","2026-03-08T16:00:00Z",MoneyComparisonBasis.PreviousWeek);
        Expect(MoneyPeriodPreset.ThisMonth,"2026-03-31T12:15:00Z",Utc,"2026-02-01T00:00:00Z","2026-03-01T00:00:00Z",MoneyComparisonBasis.ShorterMonth);
        Expect(MoneyPeriodPreset.ThisMonth,"2024-03-29T12:15:00Z",Utc,"2024-02-01T00:00:00Z","2024-02-29T12:15:00Z",MoneyComparisonBasis.MonthToDate);
        Expect(MoneyPeriodPreset.ThisMonth,"2024-01-05T08:00:00Z",Utc,"2023-12-01T00:00:00Z","2023-12-05T08:00:00Z",MoneyComparisonBasis.MonthToDate);
        Expect(MoneyPeriodPreset.PreviousMonth,"2024-04-05T08:00:00Z",Utc,"2024-02-01T00:00:00Z","2024-03-01T00:00:00Z",MoneyComparisonBasis.FullMonth);
        Expect(MoneyPeriodPreset.PreviousMonth,"2026-01-05T08:00:00Z",seoul,"2025-10-31T15:00:00Z","2025-11-30T15:00:00Z",MoneyComparisonBasis.FullMonth);
        Expect(MoneyPeriodPreset.Today,"2026-03-01T00:00:00Z",Utc,"2026-02-28T00:00:00Z","2026-02-28T00:00:00.0000001Z",MoneyComparisonBasis.PreviousDay);
        foreach(var preset in new[]{MoneyPeriodPreset.Last7Days,MoneyPeriodPreset.Last30Days,MoneyPeriodPreset.DefaultRecent})
        {
            var range=MoneyPeriods.Range(preset,At,ny);
            var pair=MoneyComparisonPeriods.From(range,preset,ny)!;
            check(pair.Previous.ToUtc==range.FromUtc && pair.Previous.ToUtc-pair.Previous.FromUtc==range.ToUtc-range.FromUtc &&
                pair.Basis==MoneyComparisonBasis.EqualDuration,"Rolling comparison did not preserve elapsed time.");
        }
        var custom=new HistoryRange(At.AddMinutes(-37),At);
        check(MoneyComparisonPeriods.From(custom,null,ny)?.Previous==new HistoryRange(At.AddMinutes(-74),At.AddMinutes(-37)),
            "Custom interval was rounded to a day.");
        check(MoneyComparisonPeriods.From(custom,MoneyPeriodPreset.AllTime,Utc) is null &&
            MoneyComparisonPeriods.From(default,null,Utc) is null && MoneyComparisonPeriods.From(custom,(MoneyPeriodPreset)999,Utc) is null &&
            MoneyComparisonPeriods.From(new(DateTimeOffset.MinValue,DateTimeOffset.MinValue.AddTicks(1)),null,Utc) is null,
            "Invalid, unavailable or all-time comparison admitted.");
    }

    private static void Quality(MoneyComparison pair,Action<bool,string> check)
    {
        var current=pair.Current;
        var previous=pair.Previous;
        var empty=previous with {Sources=[],ObservedNet=null,UnresolvedIn=0,UnresolvedOut=0,
            BaselineValues=0,UnappliedValues=0,GapRecords=0,UnprovenQuantityValues=0};
        var missing=new MoneyComparison(current,empty,pair.Periods);
        check(!missing.CanCalculateChange && missing.Total(Income,true) is {Previous:null,Current:160,Change:null} &&
            !missing.OffersHistory(empty.History()) && missing.Lines(Net,true).All(l=>l.Amounts.Previous is null && !l.HasPrevious),
            "Missing window appeared as zero or entered the difference.");
        var zero=empty with {ObservedNet=0};
        var present=new MoneyComparison(current,zero,pair.Periods);
        check(present.CanCalculateChange && present.Total(Income,true)==new MoneyComparisonAmounts(0,160,160) &&
            present.OffersHistory(zero.History()), "Verified comparison with observed zero was suppressed.");
        var start=empty with {BaselineValues=1};
        var baseline=new MoneyComparison(current,start,pair.Periods);
        check(!baseline.CanCalculateChange && baseline.Total(Net,false).Previous is null && baseline.OffersHistory(start.History()),
            "Starting balance was counted as activity or excluded from evidence.");
        foreach(var incomplete in new[]{previous with{GapRecords=1},previous with{UnappliedValues=1},previous with{UnprovenQuantityValues=1}})
        {
            var view=new MoneyComparison(current,incomplete,pair.Periods);
            check(!view.CanCalculateChange && view.Total(Income,true) is {Previous:100,Current:160,Change:null} &&
                view.Lines(Net,true).All(l=>l.Amounts.Change is null) && view.OffersHistory(incomplete.History()),
                "Gap, failed application or unproven quantity erased actual totals or showed a comparison.");
            var swapped=new MoneyComparison(incomplete with{Range=current.Range},previous,pair.Periods);
            check(!swapped.CanCalculateChange && swapped.Total(Expense,false).Change is null,"Incomplete current period reported a numeric difference.");
        }
        foreach(var wrong in new[]{previous with{Dataset=Guid.NewGuid()},previous with{Revision=Guid.NewGuid()},
            previous with{Fence=current.Fence+1},previous with{Wallet=new("character",8888,2000)},previous with{Range=current.Range}})
        {
            try{_=new MoneyComparison(current,wrong,pair.Periods);check(false,"Different wallet or snapshot accepted.");}
            catch(ArgumentException){check(true,"Rejected inconsistent comparison.");}
        }
        var large=new MoneyComparison(current with{Sources=[new(Sale,long.MaxValue,0,0,0)]},
            previous with{Sources=[new(Sale,0,long.MaxValue,0,0)]},pair.Periods);
        check(large.Total(Net,true).Change==(decimal)long.MaxValue*2 && large.Lines(Net,true).Single().Amounts.Change==(decimal)long.MaxValue*2,
            "Signed change overflowed on opposite extremes.");
        var balanced=new MoneyComparison(current with{Sources=[new(Sale,100,100,0,0)]},zero,pair.Periods);
        check(balanced.Lines(Net,true) is [{HasCurrent:true,HasPrevious:false,Amounts.Current:0}] &&
            balanced.OffersHistory(current.History(Sale,true)), "Net zero hid an active source.");
    }

    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        Dates(check);
        var directory=Path.Combine(root,"period-comparison");
        var path=Path.Combine(directory,"ledger.db");
        var range=MoneyPeriods.Range(MoneyPeriodPreset.ThisMonth,At,Utc);
        var periods=MoneyComparisonPeriods.From(range,MoneyPeriodPreset.ThisMonth,Utc)!;
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        await using var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        long sequence=0;
        FlowLeg Leg(FlowCause cause,long amount,Confidence confidence=Confidence.Confirmed) =>
            new(Wallet,Gil,"Gil",true,confidence==Confidence.Unclassified?FlowKind.Unknown:amount>0?FlowKind.Acquisition:FlowKind.Expenditure,
                Math.Abs(amount),confidence,true,"synthetic",amount<0,Cause:cause);
        void Save(DateTimeOffset time,params FlowLeg[] flows)
        {
            if(writer.TryEnqueue(new(Character,new(session.Id,"comparison",++sequence),time,sequence,"offline","two periods",[],[..flows]))
                !=AdmissionResult.Accepted)throw new InvalidOperationException("Comparison fixture rejected.");
        }
        Save(periods.Previous.FromUtc.AddTicks(-1),Leg(Sale,700));
        Save(periods.Previous.FromUtc,Leg(Sale,100));
        Save(periods.Previous.FromUtc.AddDays(1),Leg(FlowCause.Unspecified,-5,Confidence.Unclassified));
        Save(periods.Previous.ToUtc.AddTicks(-1),Leg(Purchase,-70,Confidence.Estimated));
        Save(range.FromUtc,Leg(Sale,40),Leg(Reward,120,Confidence.Estimated));
        Save(range.FromUtc.AddDays(1),Leg(FlowCause.Unspecified,9,Confidence.Unclassified));
        Save(range.FromUtc.AddDays(2),Leg(Purchase,-30),Leg(Sale,999) with{IsCurrency=false});
        Save(range.ToUtc.AddTicks(-1),Leg(Purchase,-10,Confidence.Estimated));
        Save(range.ToUtc,Leg(Reward,900));
        await writer.FlushAsync();
        var current=await reader.MoneyFlowAsync(range);
        var previous=await reader.MoneyFlowAsync(periods.Previous,current.Fence,current.Dataset,current.Revision);
        var pair=new MoneyComparison(current,previous,periods);
        check(current.UnresolvedIn==9 && previous.UnresolvedOut==5 && pair.CanCalculateChange,"Earlier or selected unresolved amounts were attributed to a source.");
        check(pair.Total(Income,true)==new MoneyComparisonAmounts(100,160,60) &&
            pair.Total(Expense,true)==new MoneyComparisonAmounts(70,40,-30) && pair.Total(Net,true)==new MoneyComparisonAmounts(30,120,90),
            "Classified income, spending or net disagreed with half-open boundaries.");
        check(pair.Total(Income,false)==new MoneyComparisonAmounts(100,40,-60) &&
            pair.Total(Expense,false)==new MoneyComparisonAmounts(0,30,30) && pair.Total(Net,false)==new MoneyComparisonAmounts(100,10,-90),
            "Confirmed-only comparison leaked estimated amounts.");
        check(pair.Lines(Net,true).Select(l=>l.Cause).SequenceEqual([Reward,Sale,Purchase]) &&
            pair.Lines(Net,true)[0] is {HasPrevious:false,HasCurrent:true,Amounts.Change:120},
            "Source order or one-sided transition changed.");
        check(pair.Lines(Expense,false) is [{Cause:Purchase,HasPrevious:false,HasCurrent:true,Amounts.Change:30}] &&
            pair.Lines(Income,false) is [{Cause:Sale,Amounts.Change:-60}], "Selected comparison metric or admission was ignored.");
        Quality(pair,check);
        foreach(var metric in Enum.GetValues<MoneyComparisonMetric>())
        foreach(var estimates in new[]{false,true})
        {
            var rows=pair.Lines(metric,estimates);
            var total=pair.Total(metric,estimates);
            check(rows.Sum(row=>row.Amounts.Previous)==total.Previous && rows.Sum(row=>row.Amounts.Current)==total.Current &&
                rows.Sum(row=>row.Amounts.Change)==total.Change,"Source totals disagree with period metrics.");
        }
        var clock=new Clock();
        var browser=new LedgerBrowser(timeProvider:clock);
        try
        {
            check(!browser.TryLoadMoneyComparison(browser.State),"Unprepared comparison opened.");
            browser.Open(path,Character,LedgerPurpose.Offline); await browser.PendingOperation;
            browser.SelectMoneyPeriod(MoneyPeriodPreset.AllTime); await browser.PendingOperation;
            var all=browser.State;
            check(!browser.TryLoadMoneyComparison(all) && !browser.TryCloseMoneyComparison(all),"All-time view offered a previous range.");
            browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisMonth); await browser.PendingOperation;
            var frame=browser.State;
            check(frame.Error is null && frame.Filter.Range==range && browser.TryLoadMoneyTrend(frame.MoneyFlow!,StatisticsPeriod.Week),
                "Original trend not prepared for comparison.");
            await browser.PendingOperation;
            var prepared=browser.State;
            var trend=prepared.MoneyTrend;
            check(!browser.TryLoadMoneyComparison(frame) && !browser.TryLoadMoneyComparison(prepared with{}) &&
                !browser.TryCloseMoneyComparison(prepared),"Stale, cloned or missing comparison accepted.");
            Save(periods.Previous.FromUtc.AddHours(1),Leg(Sale,4000));
            Save(range.FromUtc.AddHours(1),Leg(Sale,5000));
            await writer.FlushAsync();
            clock.UtcNow=At.AddDays(3);
            check(browser.TryLoadMoneyComparison(prepared),"Prepared comparison not accepted.");
            await browser.PendingOperation;
            var displayed=browser.State;
            var comparison=displayed.PeriodComparison!;
            check(displayed.Error is null && comparison is not null && ReferenceEquals(comparison.Current,frame.MoneyFlow) &&
                comparison.Periods==periods && comparison.Previous.Fence==current.Fence &&
                comparison.Total(Net,true)==pair.Total(Net,true) && ReferenceEquals(displayed.MoneyTrend,trend),
                "Clock, later commits or current balance replaced one side of the comparison.");
            var idle=browser.PendingOperation;
            check(!browser.TryLoadMoneyComparison(displayed) && !browser.TryLoadWalletBalances(displayed,StatisticsPeriod.Day) &&
                !browser.TryLoadMoneyTrend(displayed.MoneyFlow!,StatisticsPeriod.Month) && !browser.TryNextMoneyTrend(displayed) &&
                ReferenceEquals(idle,browser.PendingOperation), "A hidden chart or second comparison replaced inspected data.");
            foreach(var bad in new[]{previous.History(Reward),previous.History(Purchase,false),previous.History(Sale) with{Range=new(At.AddMinutes(-1),At)},
                current.History(Reward,false),previous.History(Purchase) with{Domain="character:0:0"},previous.History(Sale) with{UnresolvedMoneyOnly=true}})
                check(!browser.TryOpenRelatedHistory(displayed,bad,HistoryOrigin.Dashboard) && ReferenceEquals(idle,browser.PendingOperation),
                    "Invalid or hidden comparison filter replaced the displayed view.");
            foreach(var side in new[]{comparison!.Previous,comparison.Current})
            {
                foreach(var filter in new[]{side.History(),side.UnresolvedHistory(),side.History(Sale,false),
                    side.History(Purchase),side==comparison.Current?side.History(Reward):side.History(Sale)})
                {
                    var start=browser.State;
                    check(comparison.OffersHistory(filter) && browser.TryOpenRelatedHistory(start,filter,HistoryOrigin.Dashboard),
                        "Valid side-specific comparison history rejected.");
                    await browser.PendingOperation;
                    var opened=browser.State;
                    check(opened.Error is null && opened.Filter==filter && ReferenceEquals(opened.MoneyFlow,side) &&
                        opened.PeriodComparison is null && ReferenceEquals(opened.HistoryReturn?.PeriodComparison,comparison) &&
                        opened.Dashboard!.Fence==current.Fence && opened.Rows.Length>0 &&
                        opened.Rows.All(r=>r.ObservedAt>=filter.Range.FromUtc && r.ObservedAt<filter.Range.ToUtc && r.Commit<=current.Fence),
                        "Drill-down escaped its saved period or lost the return point.");
                    if(filter.Cause is { } selected)
                    {
                        var expected=side.Sources.Single(row=>row.Cause==selected);
                        var estimate=filter.MoneyScope==MoneyHistoryScope.SourceWithEstimates;
                        check(opened.Activities.Sum(a=>a.SelectedMoney!.Income(true))==expected.Income(estimate) &&
                            opened.Activities.Sum(a=>a.SelectedMoney!.Expense(true))==expected.Expense(estimate),
                            "Comparison history disagreed with selected source amount.");
                        check(browser.TryLoadGilReview(opened),"Comparison source review unavailable.");
                        await browser.PendingOperation;
                        opened=browser.State;
                        check(opened.SourceReview is { } ranked&&ranked.Total.Income(true)==expected.Income(estimate)&&
                            ranked.Total.Expense(true)==expected.Expense(estimate)&&ranked.Fence==current.Fence&&
                            ranked.Filter.Range==side.Range&&ReferenceEquals(opened.HistoryReturn?.PeriodComparison,comparison),
                            "Comparison review crossed the selected side or cutoff.");
                    }
                    if(filter.UnresolvedMoneyOnly)check(opened.Rows.Length==1 && opened.Rows[0].Commit==(side==comparison.Current?6:3),
                        "Unresolved-only history leaked a different period.");
                    check(!browser.TryCloseMoneyComparison(start)&&browser.TryReturnFromHistory(opened),"Stale action closed an open history.");
                    await browser.PendingOperation;
                    check(browser.State.Error is null && ReferenceEquals(browser.State.PeriodComparison,comparison) &&
                        ReferenceEquals(browser.State.MoneyTrend,trend) && browser.State.MoneyPeriod==MoneyPeriodPreset.ThisMonth &&
                        browser.State.Filter.Range==range,"Comparison return re-read the newer month or dropped the prior chart.");
                }
            }
            check(!browser.TryCloseMoneyComparison(displayed) && browser.TryCloseMoneyComparison(browser.State) &&
                browser.State.PeriodComparison is null && ReferenceEquals(browser.State.MoneyFlow,prepared.MoneyFlow) &&
                ReferenceEquals(browser.State.MoneyTrend,trend),"Closing comparison changed the prepared snapshot.");
            browser.Refresh(new(range),false); await browser.PendingOperation;
            check(browser.State.MoneyFlow?.Income(true)==5160 && browser.State.PeriodComparison is null &&
                browser.TryLoadMoneyComparison(browser.State),"Newer query did not pick up the later save.");
            await browser.PendingOperation;
            var custom=browser.State;
            check(custom.PeriodComparison?.Periods.Basis==MoneyComparisonBasis.EqualDuration &&
                custom.PeriodComparison.Periods.Previous.ToUtc==range.FromUtc,"Custom range reused the previous preset.");
            browser.ResetFilters();await browser.PendingOperation;
            check(browser.State.PeriodComparison is null && !browser.TryCloseMoneyComparison(custom),"Reset left a stale comparison open.");
            check(browser.TryLoadWalletBalances(browser.State,StatisticsPeriod.Day),"Wallet was displaced after reset.");
            await browser.PendingOperation;
            check(!browser.TryLoadMoneyComparison(browser.State) && browser.TryCloseWalletBalances(browser.State),"Comparison displaced wallet details.");
            await browser.StopAsync();
            check(!browser.TryLoadMoneyComparison(browser.State),"Stopped browser opened a comparison.");
        }
        finally{await browser.StopAsync();}
        var result=new {Synthetic=true,Current=range,Previous=periods.Previous,Rule=periods.Basis.ToString(),current.Fence,
            Income=pair.Total(Income,true),Expense=pair.Total(Expense,true),Net=pair.Total(Net,true),
            NetConfirmed=pair.Total(Net,false),Sources=pair.Lines(Net,true)};
        await File.WriteAllTextAsync(Path.Combine(directory,"comparison.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset UtcNow {get;set;}=At;
        public override DateTimeOffset GetUtcNow()=>UtcNow;
        public override TimeZoneInfo LocalTimeZone=>Utc;
    }
}
