using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneySourceTrendScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9876);
    private static readonly LedgerDomain Wallet = new("character", Character.ContentId, 2000);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = new(2026,10,30,0,0,0,TimeSpan.Zero);
    private static readonly HistoryRange Range = new(At,At.AddDays(6));
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private const StatisticsPeriod Day = StatisticsPeriod.Day;
    private const FlowCause Sale = FlowCause.NpcSale, Purchase = FlowCause.NpcPurchase, Reward = FlowCause.RouletteBonus;

    private static FlowLeg Leg(FlowCause cause, long amount, bool estimate = false) =>
        new(Wallet,Gil,"Gil",true,amount>0?FlowKind.Acquisition:FlowKind.Expenditure,Math.Abs(amount),
            estimate?Confidence.Estimated:Confidence.Confirmed,true,"offline source trend",amount<0,Cause:cause);

    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var folder = Path.Combine(root,"source-trend");
        var path = Path.Combine(folder,"ledger.db");
        var session = new LedgerSession(Guid.NewGuid(),Character);
        var reader = new LedgerReader(path,Character,LedgerPurpose.Offline);
        long sequence = 0;
        await using var writer = await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        void Save(DateTimeOffset time, params FlowLeg[] legs)
        {
            var value = new CaptureEnvelope(Character,new(session.Id,"source-trend",++sequence),time,sequence,
                "synthetic","isolated chart source",[],[..legs]);
            if(writer.TryEnqueue(value)!=AdmissionResult.Accepted)throw new InvalidOperationException("Source chart fixture rejected.");
        }
        Save(At.AddTicks(-1),Leg(Sale,99));
        Save(At,Leg(Sale,100),Leg(Sale,20,true),Leg(Purchase,-30,true),Leg(Sale,999) with {IsCurrency=false},
            Leg(Sale,888) with{QuantityVerified=false},Leg(Sale,777) with{Kind=FlowKind.Transfer});
        Save(At.AddHours(2),Leg(Sale,35,true),Leg(Reward,60,true));
        Save(At.AddHours(3),Leg(Sale,555) with{Domain=new("character",Character.ContentId,1)},
            Leg(Sale,444) with{Asset=new(AssetNamespace.Item,1,true)},Leg(Sale,333) with{Kind=FlowKind.Conversion});
        Save(At.AddDays(1),Leg(Sale,15,true),Leg(Purchase,-40));
        Save(At.AddDays(2).AddHours(6),Leg(FlowCause.Unspecified,12));
        Save(At.AddDays(3),Leg(Sale,42) with{Kind=FlowKind.Unknown,Confidence=Confidence.Unclassified});
        Save(At.AddDays(4),Leg(Reward,120,true));
        Save(Range.ToUtc.AddTicks(-1),Leg(Sale,45));
        Save(Range.ToUtc,Leg(Sale,1111));
        await writer.FlushAsync();
        var money = await reader.MoneyFlowAsync(Range);
        var daily = await reader.MoneyTrendAsync(Range,Day,Utc);
        var sales = daily.ForSource(Sale,true);
        var confirmed = daily.ForSource(Sale,false);
        var buys = daily.ForSource(Purchase,true);
        check(money.Income(true)==407 && money.Expense(true)==70 && money.Income(false)==157 && money.Expense(false)==40 &&
            money.UnresolvedIn==42, "Fixture classified an invalid wallet leg or lost an eligible one.");
        check(daily.SelectedSource is null && sales.Matches(money) && confirmed.SelectedSource==Sale && !confirmed.IncludesEstimates &&
            sales.WindowFromUtc==daily.WindowFromUtc && sales.WindowToUtc==daily.WindowToUtc && daily.Points.Length==6,
            "Source projection changed the fixed snapshot.");
        check(sales.Points.Select(p=>p.Amounts.Income(true)).SequenceEqual([155L,15L,0L,0L,0L,45L]) &&
            confirmed.Points.Select(p=>p.Amounts.Income(true)).SequenceEqual([100L,0L,0L,0L,0L,45L]) &&
            sales.Points[0].FlowLegs==3 && confirmed.Points[0].FlowLegs==1, "Source split ignored per-leg confidence or merged unrelated legs.");
        check(buys.Points.Select(p=>p.Amounts.Expense(true)).SequenceEqual([30L,40L,0L,0L,0L,0L]) &&
            buys.Points.All(p=>p.Amounts.Income(true)==0), "Purchases picked up unrelated receipts.");
        check(daily.Points[3].UnresolvedIn==42 && daily.Points[3].HasEvidence &&
            sales.Points.All(p=>p.ObservedNet is null && p.Difference(true) is null &&
                p.UnresolvedIn==0 && p.UnresolvedOut==0 && p.GapRecords==0 && p.BaselineValues==0) &&
            !sales.Points[3].HasEvidence, "Unattributed wallet evidence became source-specific.");
        check(daily.ForSource(FlowCause.Unspecified,true).Points[2].Amounts.ConfirmedIncome==12 &&
            daily.ForSource(FlowCause.FirstTimeBonus,true).Points.All(p=>!p.HasEvidence), "Null source selection and unspecified source were conflated.");
        check(!confirmed.Points[1].HasEvidence && sales.Points[1].HasEvidence &&
            !daily.ForSource(Reward,false).Points.Any(p=>p.HasEvidence), "Estimated-only interval offered confirmed activity.");
        try { daily.ForSource((FlowCause)98765,true); check(false,"Unsupported source accepted."); }
        catch(ArgumentOutOfRangeException) { check(daily.SelectedSource is null, "Bad source mutated the chart."); }
        foreach(var point in daily.Points)
        {
            check(daily.OffersHistory(daily.History(point))==point.HasEvidence, "Whole-wallet interval admission changed.");
            var split=daily.Sources.Where(row=>row.FromUtc==point.FromUtc);
            check(split.Sum(row=>row.Amounts.Income(true))==point.Amounts.Income(true) &&
                split.Sum(row=>row.Amounts.Expense(true))==point.Amounts.Expense(true) &&
                split.Sum(row=>row.Amounts.Net(false))==point.Amounts.Net(false), "Source components did not add back to a bucket.");
        }
        foreach (var chart in new[]{sales,confirmed,buys,daily.ForSource(Reward,true),daily.ForSource(FlowCause.Unspecified,true)})
        {
            foreach (var point in chart.Points)
            {
                var filter=chart.History(point);
                if(!point.HasEvidence)
                {
                    check(!daily.OffersHistory(filter) && !chart.OffersHistory(filter), "Empty source interval was navigable.");
                    continue;
                }
                check(daily.OffersHistory(filter) && chart.OffersHistory(filter) && filter.Cause==chart.SelectedSource &&
                    filter.MoneyScope==(chart.IncludesEstimates?MoneyHistoryScope.SourceWithEstimates:MoneyHistoryScope.ConfirmedSource) &&
                    filter.Range==new HistoryRange(point.FromUtc,point.ToUtc) && filter.ExactAsset==Gil && filter.Domain==Wallet.ToString(),
                    "Source point generated a different time, unit, wallet or confidence filter.");
                var groups = await reader.ActivitiesAsync(filter,fence:chart.Fence,dataset:chart.Dataset,revision:chart.Revision);
                check(groups.Items.All(a=>a.SelectedMoney?.Cause==chart.SelectedSource) &&
                    groups.Items.Sum(a=>a.SelectedMoney!.Income(true))==point.Amounts.Income(true) &&
                    groups.Items.Sum(a=>a.SelectedMoney!.Expense(true))==point.Amounts.Expense(true),
                    "Filtered source totals disagree with grouped history.");
                var raw=await reader.HistoryAsync(filter,fence:chart.Fence,dataset:chart.Dataset,revision:chart.Revision);
                check(raw.Items.Where(r=>r.SelectedMoney is not null).All(r=>r.SelectedMoney!.Cause==chart.SelectedSource)&&
                    raw.Items.Sum(r=>r.SelectedMoney?.Income(true)??0)==point.Amounts.Income(true)&&
                    raw.Items.Sum(r=>r.SelectedMoney?.Expense(true)??0)==point.Amounts.Expense(true),
                    "Chart contributions do not reconcile with direct raw source amounts.");
                var ranking=await reader.SourceGilAsync(filter,chart.Fence,chart.Dataset,chart.Revision);
                check(ranking.Records==raw.Items.Count(r=>r.SelectedMoney is not null)&&
                    ranking.Total.Income(true)==point.Amounts.Income(true)&&ranking.Total.Expense(true)==point.Amounts.Expense(true)&&
                    ranking.Total.Cause==chart.SelectedSource,"Ranked chart originals lost the source or time filter.");
            }
        }
        foreach(var zone in new[]{Utc,TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul"),TimeZoneInfo.FindSystemTimeZoneById("America/New_York")})
        foreach(var period in Enum.GetValues<StatisticsPeriod>())
        {
            var chart = await reader.MoneyTrendAsync(Range,period,zone,fence:daily.Fence);
            check(chart.Matches(money) && chart.Points[0].FromUtc==Range.FromUtc && chart.Points[^1].ToUtc==Range.ToUtc &&
                chart.Sources.All(a=>chart.Points.Any(p=>p.FromUtc==a.FromUtc)), "Calendar bucketing lost a boundary.");
            foreach(var row in money.Sources)
            {
                var full = chart.ForSource(row.Cause,true);
                var definite = chart.ForSource(row.Cause,false);
                check(full.Points.Sum(p=>p.Amounts.Income(true))==row.Income(true) && full.Points.Sum(p=>p.Amounts.Expense(true))==row.Expense(true) &&
                    definite.Points.Sum(p=>p.Amounts.Income(true))==row.Income(false) && definite.Points.Sum(p=>p.Amounts.Expense(true))==row.Expense(false),
                    "Time zone, DST or resolution changed an included source.");
            }
        }
        var browser = new LedgerBrowser(timeProvider:new Clock());
        try
        {
            browser.Open(path,Character,LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(new(Range),false); await browser.PendingOperation;
            check(browser.TryLoadMoneyTrend(browser.State.MoneyFlow!,Day), "Prepared wallet refused trend."); await browser.PendingOperation;
            var frame = browser.State;
            var displayed = frame.MoneyTrend!;
            var include = displayed.ForSource(Sale,true);
            var only = displayed.ForSource(Sale,false);
            var included = include.History(include.Points[0]);
            var single = only.History(only.Points[0]);
            var idle = browser.PendingOperation;
            foreach(var bad in new[]{only.History(only.Points[1]),included with{Range=new(At.AddSeconds(1),At.AddDays(1))},
                included with{Cause=FlowCause.FirstTimeBonus},included with{Domain="wrong"},included with{MoneyScope=null},
                included with{ExactAsset=new(AssetNamespace.Item,2)},included with{GapsOnly=true}})
                check(!browser.TryOpenRelatedHistory(frame,bad,HistoryOrigin.Dashboard) && ReferenceEquals(idle,browser.PendingOperation),
                    "Fabricated source interval started a query.");
            check(!browser.TryOpenRelatedHistory(frame with{},included,HistoryOrigin.Dashboard) &&
                !browser.TryNextMoneyTrend(frame) && !browser.TryNextMoneyTrend(frame,true) && ReferenceEquals(idle,browser.PendingOperation),
                "Cloned frame or unavailable chart page started work.");
            Save(At.AddHours(4),Leg(Sale,8900)); await writer.FlushAsync();
            foreach(var filter in new[]{single,included})
            {
                check(browser.TryOpenRelatedHistory(browser.State,filter,HistoryOrigin.Dashboard), "Eligible chart click was rejected.");
                await browser.PendingOperation;
                var opened = browser.State;
                var estimates=filter==included;
                check(opened.Error is null && opened.HistoryReturn?.Origin==HistoryOrigin.Dashboard && opened.Filter==filter &&
                    opened.Dashboard?.Fence==daily.Fence && opened.Rows.Length==(estimates?2:1) &&
                    opened.Activities.Sum(r=>r.SelectedMoney!.Income(true))==(estimates?155:100), "New save escaped the chart fence or confidence selection.");
                var raw = Path.Combine(folder,estimates?"included.csv":"confirmed.csv");
                await LedgerDataManagement.ExportCsvAsync(reader,filter,opened.Page!,raw);
                check(MoneyHistoryScenarios.Csv(raw).Skip(1).Select(r=>r[1]).Distinct().Order().SequenceEqual(estimates?new[]{"2","3"}:new[]{"2"}),
                    "Drill-down CSV dropped original members or included a future commit.");
                check(browser.TryReturnFromHistory(opened), "Source drill-down could not return."); await browser.PendingOperation;
                check(browser.State.Error is null && ReferenceEquals(displayed,browser.State.MoneyTrend) &&
                    browser.State.Filter.Range==Range && !browser.TryOpenRelatedHistory(frame,included,HistoryOrigin.Dashboard),
                    "Return lost the original chart, or an old frame was accepted.");
            }
            browser.Refresh(new(new HistoryRange(At.AddDays(-180),Range.ToUtc)),false); await browser.PendingOperation;
            check(browser.TryLoadMoneyTrend(browser.State.MoneyFlow!,Day), "Long trend rejected."); await browser.PendingOperation;
            var top=browser.State;
            var newChart=top.MoneyTrend!;
            check(newChart.Fence>daily.Fence && newChart.ForSource(Sale,true).Points.Sum(p=>p.Amounts.Income(true))==9214 &&
                newChart.OlderWindowToUtc is not null && browser.TryNextMoneyTrend(top),"Long chart lost new records or first page.");
            await browser.PendingOperation;
            var old=browser.State;
            check(old.MoneyTrend?.WindowToUtc==newChart.WindowFromUtc && old.MoneyTrend.Sources.IsEmpty &&
                !browser.TryNextMoneyTrend(top,true) && !browser.TryNextMoneyTrend(old) && browser.TryNextMoneyTrend(old,true),
                "Stale or empty prior chart page was accepted.");
            await browser.PendingOperation;
            check(browser.State.MoneyTrend!.Sources.SequenceEqual(newChart.Sources) &&
                browser.TryLoadWalletBalances(browser.State,Day), "First chart page changed its source split.");
            await browser.PendingOperation;
            var wallet=browser.State;
            check(!browser.TryNextMoneyTrend(wallet) && !browser.TryLoadMoneyTrend(wallet.MoneyFlow!,StatisticsPeriod.Month) &&
                browser.TryCloseWalletBalances(wallet), "Hidden trend replaced an inspected wallet.");
        }
        finally {await browser.StopAsync();}
        var frozen=await reader.MoneyTrendAsync(Range,Day,Utc,fence:daily.Fence);
        check(frozen.Sources.SequenceEqual(daily.Sources) && frozen.Points.SequenceEqual(daily.Points),
            "Appending late money changed the frozen chart.");
        using (var db=SqliteRuntime.Open(path,false))
        { SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_cause_parent"); SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_cause_log"); }
        var legacy = await reader.MoneyTrendAsync(Range,Day,Utc,fence:daily.Fence);
        check(legacy.Sources.SequenceEqual(daily.Sources) && legacy.Points.SequenceEqual(daily.Points),
            "Optional activity indexes changed source buckets.");
        var result=new {Synthetic=true,daily.Fence,Income=money.Income(true),Expense=money.Expense(true),
            ConfirmedIncome=money.Income(false),ConfirmedExpense=money.Expense(false),Sources=daily.Sources,
            Sales=sales.Points.Select(p=>p.Amounts.Income(true)),SalesConfirmed=confirmed.Points.Select(p=>p.Amounts.Income(false))};
        await File.WriteAllTextAsync(Path.Combine(folder,"sources.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
    }

    private sealed class Clock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => Utc;
    }
}
