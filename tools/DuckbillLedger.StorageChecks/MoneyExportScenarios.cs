using System.Globalization;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyExportScenarios
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly CharacterKey Character = new(GameRegion.Korea,9879);
    private static readonly LedgerDomain Wallet = new("character",Character.ContentId,2000);
    private static readonly AssetKey Gil = new(AssetNamespace.Item,1);
    private static readonly DateTimeOffset At = new(2026,3,31,12,15,0,TimeSpan.Zero);
    private const FlowCause Sale=FlowCause.NpcSale, Purchase=FlowCause.NpcPurchase, Reward=FlowCause.RouletteBonus;
    private const MoneyCsvKind Summary=MoneyCsvKind.Sources, Comparison=MoneyCsvKind.Comparison, Trend=MoneyCsvKind.Trend;
    private sealed class ExportClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()=>At;
        public override TimeZoneInfo LocalTimeZone=>Utc;
    }
    private sealed class Progress(Action<StatisticsExportProgress> publish) : IProgress<StatisticsExportProgress>
    {
        public void Report(StatisticsExportProgress value)=>publish(value);
    }

    private static readonly string[] WalletFields = ["observed_net","difference","unresolved_in","unresolved_out","compared_values",
        "baselines","unapplied","unit_unknown","gaps","latest_saved_balance","balance_coverage","balance_observed_at_utc"];
    private static readonly string[] Changes = ["income_change","expense_change","net_change"];
    private static bool Empty(Dictionary<string,string> row, params string[] keys) => keys.All(k=>row[k]=="");
    private static long Sum(IEnumerable<Dictionary<string,string>> rows,string key) =>
        rows.Where(r=>r[key]!="").Sum(r=>long.Parse(r[key],CultureInfo.InvariantCulture));
    private static DateTimeOffset Instant(string value) => DateTimeOffset.Parse(value,CultureInfo.InvariantCulture);

    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"money-csv");
        var path=Path.Combine(folder,"ledger.db");
        var range=MoneyPeriods.Range(MoneyPeriodPreset.ThisMonth,At,Utc);
        var earlier=MoneyComparisonPeriods.From(range,MoneyPeriodPreset.ThisMonth,Utc)!.Previous;
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        await using var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        int checks=0;
        void Verify(bool condition,string message) {check(condition,message);checks++;}
        long sequence=0;
        FlowLeg Leg(FlowCause cause,long amount,Confidence confidence=Confidence.Confirmed) =>
            new(Wallet,Gil,"Gil",true,confidence==Confidence.Unclassified?FlowKind.Unknown:amount>0?FlowKind.Acquisition:FlowKind.Expenditure,
                Math.Abs(amount),confidence,true,"synthetic",amount<0,Cause:cause);
        void Store(DateTimeOffset time,DomainUpdate[] updates,params FlowLeg[] flows)
        {
            if(writer.TryEnqueue(new(Character,new(session.Id,"export",++sequence),time,sequence,"offline","synthetic CSV",[..updates],[..flows]))
                != AdmissionResult.Accepted)throw new InvalidOperationException("Money CSV fixture rejected.");
        }
        void Qty(DateTimeOffset time,long? before,long after) =>
            Store(time,[new(Wallet,1,before is null,true,[new(Gil,"Gil",true,before,after)])]);
        Qty(earlier.FromUtc.AddDays(-3),null,975);
        Store(earlier.FromUtc,[],Leg(Sale,100));
        Store(earlier.FromUtc.AddDays(1),[],Leg(FlowCause.Unspecified,-5,Confidence.Unclassified));
        Store(earlier.ToUtc.AddTicks(-1),[],Leg(Purchase,-70,Confidence.Estimated));
        Qty(earlier.ToUtc.AddTicks(-1),975,1000);
        Store(range.FromUtc,[],Leg(Sale,40),Leg(Reward,120,Confidence.Estimated));
        Store(range.FromUtc.AddDays(1),[],Leg(FlowCause.Unspecified,9,Confidence.Unclassified));
        Store(range.FromUtc.AddDays(2),[],Leg(Purchase,-30),Leg(Sale,99999) with{IsCurrency=false});
        Store(range.ToUtc.AddTicks(-1),[],Leg(Purchase,-10,Confidence.Estimated));
        Qty(range.ToUtc.AddTicks(-1),1000,1129);
        Store(range.ToUtc,[],Leg(Reward,999));
        await writer.FlushAsync();
        var browser=new LedgerBrowser(timeProvider:new ExportClock());
        int files=0;
        string Destination(string name)=>Path.Combine(folder,name+".csv");

        Dictionary<string,string>[] ReadFile(string output,MoneyCsvRequest request,MoneyFlowSnapshot snapshot)
        {
            var data=MoneyHistoryScenarios.Csv(output);
            var header=data[0];
            var bytes=File.ReadAllBytes(output);
            Verify(bytes[0]==239&&bytes[1]==187&&bytes[2]==191,"Missing money CSV UTF-8 BOM.");
            Verify(header.Length==44&&header.Distinct().Count()==44&&data.All(r=>r.Length==44),"Money CSV column drift.");
            var rows=data.Skip(1).Select(line=>header.Zip(line).ToDictionary(p=>p.First,p=>p.Second)).ToArray();
            Verify(rows.Length>0&&rows.All(r=>r["dataset"]==snapshot.Dataset.ToString("N")&&r["revision"]==snapshot.Revision.ToString("N")&&
                r["fence"]==snapshot.Fence.ToString(CultureInfo.InvariantCulture)),"Export lost the fixed source.");
            Verify(rows.All(r=>r["report"]==request.Kind.ToString() && r["include_estimates"]==(request.IncludeEstimates?"1":"0")&&
                Instant(r["range_from_utc"])==snapshot.Range.FromUtc&&Instant(r["range_to_exclusive_utc"])==snapshot.Range.ToUtc&&
                Instant(r["from_local"])==Instant(r["from_utc"])&&Instant(r["to_exclusive_local"])==Instant(r["to_exclusive_utc"])),
                "CSV range, offset or estimate setting mismatch.");
            Verify(rows.All(r=>r["scope"]=="Wallet" ? r["source"]=="" : r["scope"]=="Source"&&r["source"]!=""&&Empty(r,WalletFields)),
                "Leaked wallet evidence to a source.");
            Verify(request.IncludeEstimates || rows.All(r=>Empty(r,"estimated_income","estimated_expense")&&r["income"]==r["confirmed_income"]&&r["expense"]==r["confirmed_expense"]),
                "Confirmed CSV contained estimates.");
            Verify(rows.All(r=>r["income"]==""?Empty(r,"expense","classified_net"):long.Parse(r["income"])-long.Parse(r["expense"])==long.Parse(r["classified_net"])),
                "Signed net or missing values changed.");
            files++;
            return rows;
        }

        async Task<Dictionary<string,string>[]> Export(MoneyCsvRequest request,string name)
        {
            var state=browser.State;
            var file=Destination(name);
            Verify(browser.TryExportMoneyCsv(state,request,file),"Failed to start "+name);
            await browser.PendingOperation;
            var result=browser.State;
            Verify(result.Error is null && !result.Busy && result.Artifact?.Kind==DataArtifactKind.Csv &&
                result.Artifact.Path==file && result.CsvProgress is null && File.Exists(file),
                "Missing export "+name+": "+result.Error);
            Verify(ReferenceEquals(result.Dashboard,state.Dashboard)&&ReferenceEquals(result.MoneyFlow,state.MoneyFlow)&&
                ReferenceEquals(result.MoneyTrend,state.MoneyTrend)&&ReferenceEquals(result.PeriodComparison,state.PeriodComparison)&&
                result.Filter==state.Filter&&result.Rows==state.Rows,"CSV changed displayed filters, pages or chart.");
            return ReadFile(file,request,state.MoneyFlow!);
        }
        void Reject(LedgerBrowserState state,MoneyCsvRequest request)
        {
            var op=browser.PendingOperation;
            Verify(!browser.TryExportMoneyCsv(state,request,Destination("invalid"))&&ReferenceEquals(op,browser.PendingOperation)&&
                !File.Exists(Destination("invalid")),"Unexpected CSV admission "+request);
        }
        try
        {
            var sources=new MoneyCsvRequest(Summary,true);
            Reject(browser.State,sources);
            browser.Open(path,Character,LedgerPurpose.Offline);await browser.PendingOperation;
            browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisMonth);await browser.PendingOperation;
            var original=browser.State;
            var current=original.MoneyFlow!;
            Verify(current.Range==range&&current.LastBalance==1129&&current.ObservedNet==129&&current.UnresolvedIn==9&&
                current.Income(true)==160&&current.Expense(true)==40,"CSV input is incomplete: "+current);
            Reject(original with{},sources);
            Reject(original,new(Comparison,true));
            Reject(original,new(Trend,true,StatisticsPeriod.Day));
            Reject(original,new(Summary,true,Source:Sale));
            Reject(original,new(Summary,true,StatisticsPeriod.Week));
            Reject(original,new((MoneyCsvKind)123,true));
            Reject(original,null!);
            Verify(!browser.TryExportMoneyCsv(original,sources," "),"Empty destination accepted.");
            foreach(var wrong in new[]{original with{Busy=true},original with{Restore=new("fixture",Guid.NewGuid(),Guid.NewGuid(),1,0,0,null,null,"offline")},
                original with{Dashboard=original.Dashboard! with{Revision=Guid.NewGuid()}},original with{MoneyFlow=current with{Fence=current.Fence+1}},
                original with{MoneyFlow=current with{Dataset=Guid.NewGuid()}},original with{MoneyFlow=current with{Wallet=Wallet with{OwnerId=1234}}},
                original with{Filter=new(earlier)}})
                Verify(MoneyCsvSnapshot.From(wrong,sources,Utc) is null,"Inconsistent display could create a report.");
            Store(range.FromUtc.AddHours(1),[],Leg(Sale,5000));
            Store(earlier.FromUtc.AddHours(1),[],Leg(Sale,4000));
            Qty(range.ToUtc,1129,1130);
            await writer.FlushAsync();
            foreach(var estimates in new[]{true,false})
            {
                var rows=await Export(new(Summary,estimates),"sources-"+estimates);
                var wallet=rows.Single(r=>r["scope"]=="Wallet");
                var details=rows.Where(r=>r["scope"]=="Source").ToArray();
                Verify(wallet["income"]==(estimates?"160":"40")&&wallet["expense"]==(estimates?"40":"30")&&
                    wallet["observed_net"]=="129"&&wallet["unresolved_in"]=="9"&&wallet["difference"]==(estimates?"9":"119")&&
                    wallet["latest_saved_balance"]=="1129"&&wallet["balance_coverage"]=="LastKnown",
                    "Summary did not use the displayed balance or confidence.");
                Verify(details.Length==(estimates?3:2)&&details.Single(r=>r["source"]=="NpcSale")["income_share"]==(estimates?"0.25":"1")&&
                    details.Single(r=>r["source"]=="NpcPurchase")["expense_share"]=="1","Wrong source shares.");
                Verify(Sum(details,"income")==current.Income(estimates)&&Sum(details,"expense")==current.Expense(estimates)&&
                    rows.All(r=>Empty(r,Changes)&&r["side"]=="Selected"&&r["record_status"]=="Recorded"),"Source sums failed.");
            }
            Reject(original,sources);
            Verify(browser.TryLoadMoneyComparison(browser.State),"Failed to open comparison for CSV.");
            await browser.PendingOperation;
            var pair=browser.State.PeriodComparison!;
            Reject(browser.State,sources);
            Reject(browser.State,new(Comparison,true,Source:Sale));
            foreach(var estimates in new[]{true,false})
            {
                var rows=await Export(new(Comparison,estimates),"comparison-"+estimates);
                var prior=rows.Where(r=>r["side"]=="Previous").ToArray();
                var now=rows.Where(r=>r["side"]=="Selected").ToArray();
                Verify(prior.Length==(estimates?4:3)&&now.Length==prior.Length&&prior.Select(r=>r["source"]).SequenceEqual(now.Select(r=>r["source"]))&&
                    prior.All(r=>Empty(r,Changes)&&Instant(r["from_utc"])==earlier.FromUtc&&Instant(r["to_exclusive_utc"])==earlier.ToUtc),
                    "Comparison source union or prior dates differ.");
                Verify(rows.All(r=>r["comparison_basis"]=="ShorterMonth"&&r["change_status"]=="Comparable"&&Empty(r,"latest_saved_balance","balance_coverage")),
                    "Comparison relabeled a latest balance.");
                var wallet=now.Single(r=>r["scope"]=="Wallet");
                Verify(wallet["income_change"]==(estimates?"60":"-60")&&wallet["expense_change"]==(estimates?"-30":"30")&&
                    wallet["net_change"]==(estimates?"90":"-90")&&prior[0]["unresolved_out"]=="5","Comparison arithmetic mismatch.");
                foreach(var metric in Enum.GetValues<MoneyComparisonMetric>())
                {
                    var key=Changes[(int)metric];
                    Verify(Sum(now.Skip(1),key)==pair.Total(metric,estimates).Change,"Source change differs from total.");
                    foreach(var line in pair.Lines(metric,estimates))
                        Verify(now.Single(r=>r["source"]==line.Cause.ToString())[key]==line.Amounts.Change?.ToString(CultureInfo.InvariantCulture),
                            "CSV differs from displayed source change.");
                }
            }

            async Task<Dictionary<string,string>[]> Direct(MoneyCsvSnapshot sample,string name,
                Action<StatisticsExportProgress>? observe=null)
            {
                var file=Destination(name);
                var count=await LedgerDataManagement.ExportMoneyCsvAsync(reader,sample,file,new Progress(p=>observe?.Invoke(p)));
                var rows=ReadFile(file,sample.Request,sample.Current);
                Verify(count==rows.Length,"CSV progress count mismatch "+name);
                return rows;
            }
            foreach(var kind in new[]{"gap","missing","start","same","unknown-unit","unapplied"})
            {
                var before=pair.Previous with{Sources=[],ObservedNet=null,UnresolvedOut=0};
                before=kind switch{
                    "gap"=>pair.Previous with{GapRecords=1},
                    "start"=>before with{BaselineValues=1},
                    "same"=>before with{ObservedNet=0},
                    "unknown-unit"=>pair.Previous with{UnprovenQuantityValues=1},
                    "unapplied"=>pair.Previous with{UnappliedValues=1},_=>before};
                var qualified=new MoneyComparison(current,before,pair.Periods);
                var rows=await Direct(new(new(Comparison,true),current,Utc,null,qualified),kind);
                var first=rows[0];
                Verify(rows.All(r=>r["change_status"]==(kind=="same"?"Comparable":kind is "missing" or "start"?"NoActivity":"Incomplete"))&&
                    rows.All(r=>kind=="same"||Empty(r,Changes)),"Comparison calculated an unsupported change "+kind);
                if(kind is "missing" or "start")
                    Verify(first["record_status"]==(kind=="missing"?"NoActivity":"BaselineOnly")&&
                        Empty(first,"income","expense","classified_net","observed_net","unresolved_in","unresolved_out"),
                        "Absent quantities became zero.");
                else if(kind=="same")
                    Verify(first["income"]=="0"&&first["observed_net"]=="0"&&first["record_status"]=="Recorded","Actual zero omitted.");
                else
                    Verify(first["record_status"]=="Incomplete"&&first["income"]=="100"&&first["expense"]=="70",
                        "Incomplete periods lost their recorded values.");
            }
            var extreme=current with{Sources=[new(Sale,long.MaxValue,0,0,0)],ObservedNet=-long.MaxValue};
            var huge=new MoneyComparison(extreme,pair.Previous with{Sources=[new(Sale,0,long.MaxValue,0,0)]},pair.Periods);
            var large=await Direct(new(new(Comparison,true),extreme,Utc,null,huge),"extreme");
            Verify(large[^1]["net_change"]=="18446744073709551614"&&large[^2]["difference"]=="-18446744073709551614",
                "Signed decimal comparison wrapped.");
            Verify(browser.TryCloseMoneyComparison(browser.State),"Could not close comparison after export.");
            var wide=new HistoryRange(At.AddDays(-455),At);
            browser.Refresh(new(wide),false);await browser.PendingOperation;
            var all=browser.State.MoneyFlow!;
            Verify(all.Income(true)==9260&&all.Expense(true)==110&&all.LastBalance==1130,"Unexpected appended money in history.");
            foreach(var period in Enum.GetValues<StatisticsPeriod>())
            {
                Verify(browser.TryLoadMoneyTrend(all,period),"Chart preparation refused.");
                await browser.PendingOperation;
                if(period==StatisticsPeriod.Day)
                {
                    Verify(browser.TryNextMoneyTrend(browser.State),"No earlier chart window.");
                    await browser.PendingOperation;
                    Verify(browser.State.MoneyTrend!.WindowToUtc < wide.ToUtc,"Chart did not move to earlier window.");
                }
                Reject(browser.State,new(Trend,true,Source:Sale));
                Reject(browser.State,new(Trend,true,period,FlowCause.CraftResult));
                Reject(browser.State,new(Trend,true,period==StatisticsPeriod.Day?StatisticsPeriod.Week:StatisticsPeriod.Day));
                foreach(var estimates in new[]{true,false})
                foreach(var cause in new FlowCause?[]{null,Reward})
                {
                    var rows=await Export(new(Trend,estimates,period,cause),$"trend-{period}-{estimates}-{cause}");
                    var buckets=rows.Where(r=>cause.HasValue||r["scope"]=="Wallet").ToArray();
                    Verify(Instant(buckets[0]["to_exclusive_utc"])==wide.ToUtc&&Instant(buckets[^1]["from_utc"])==wide.FromUtc&&
                        buckets.Zip(buckets.Skip(1)).All(p=>Instant(p.First["from_utc"])==Instant(p.Second["to_exclusive_utc"]))&&
                        buckets.All(r=>Instant(r["from_utc"])<Instant(r["to_exclusive_utc"])),"Chart skipped or repeated part of the range.");
                    Verify(rows.All(r=>r["period"]==period.ToString()&&r["side"]=="Interval"&&Empty(r,"latest_saved_balance","comparison_basis")&&Empty(r,Changes)),
                        "Chart included wallet balance or comparison metadata.");
                    if(period==StatisticsPeriod.Day)Verify(buckets.Length==456,"Daily export truncated the earlier or newest window.");
                    if(cause.HasValue)
                    {
                        Verify(rows.All(r=>r["source"]=="RouletteBonus"&&Empty(r,"income_share","expense_share"))&&
                            Sum(rows,"income")== (estimates?120:0)&&Sum(rows,"expense")==0&&Sum(rows,"classified_legs")== (estimates?1:0),
                            "Source-specific CSV exported another cause or estimated amount.");
                        Verify(rows.Any(r=>r["record_status"]=="NoClassifiedAmount"&&r["income"]=="0"),"Empty selected-source buckets disappeared.");
                    }
                    else
                    {
                        var details=rows.Where(r=>r["scope"]=="Source").ToArray();
                        Verify(Sum(buckets,"income")==all.Income(estimates)&&Sum(details,"income")==all.Income(estimates)&&
                            Sum(buckets,"expense")==all.Expense(estimates)&&Sum(details,"expense")==all.Expense(estimates)&&
                            Sum(details,"classified_legs")==Sum(buckets,"classified_legs"),"CSV totals over all windows did not match summary.");
                        Verify(Sum(buckets,"observed_net")==all.ObservedNet&&Sum(buckets,"unresolved_in")==all.UnresolvedIn&&
                            Sum(buckets,"unresolved_out")==all.UnresolvedOut&&Sum(buckets,"baselines")==1&&
                            buckets.Any(r=>r["record_status"]=="NoActivity"&&Empty(r,"observed_net","income","expense")),
                            "Wallet evidence or absence misreported.");
                    }
                }
            }

            var eastern=TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
            var chart=await reader.MoneyTrendAsync(wide,StatisticsPeriod.Day,eastern,fence:all.Fence,dataset:all.Dataset,revision:all.Revision);
            var daily=new MoneyCsvSnapshot(new(Trend,true,StatisticsPeriod.Day),all,Utc,chart,null);
            var pages=new List<StatisticsExportProgress>();
            var firstWrite=true;
            var east=await Direct(daily,"calendar",p=>{
                pages.Add(p);
                if(!firstWrite)return;
                firstWrite=false;
                Store(wide.FromUtc.AddHours(2),[],Leg(Sale,123456));
                writer.FlushAsync().GetAwaiter().GetResult();
            });
            var calendar=east.Where(row=>row["scope"]=="Wallet").ToArray();
            Verify(calendar.All(row=>row["time_zone"]==eastern.Id)&&
                calendar.Any(row=>Instant(row["to_exclusive_utc"])-Instant(row["from_utc"])==TimeSpan.FromHours(23))&&
                calendar.Any(row=>Instant(row["to_exclusive_utc"])-Instant(row["from_utc"])==TimeSpan.FromHours(25)),
                "Chart calendar or daylight saving changes lost.");
            Verify(Sum(calendar,"income")==9260&&pages.Count==4&&pages[^1].RowsWritten==east.Length&&
                pages.Zip(pages.Skip(1)).All(p=>p.First.WindowFromUtc==p.Second.WindowToUtc&&p.First.RowsWritten<p.Second.RowsWritten&&
                    p.First.PagesRead+1==p.Second.PagesRead),"Concurrent append leaked into saved CSV or progress changed.");
            var custom=TimeZoneInfo.CreateCustomTimeZone("=sample,zone",TimeSpan.FromHours(2),"Synthetic","Synthetic");
            var oldCulture=CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("fr-FR");
                var sample=await Direct(new(sources,current,custom,null,null),"escaped");
                Verify(sample.All(r=>r["time_zone"]=="'=sample,zone"&&Instant(r["from_local"]).Offset==TimeSpan.FromHours(2))&&
                    sample.Single(r=>r["source"]=="NpcSale")["income_share"]=="0.25","CSV quoting or invariant decimals lost.");
            }
            finally { CultureInfo.CurrentCulture=oldCulture; }

            bool Clean(string name)=>!File.Exists(Destination(name))&&!Directory.EnumerateFiles(folder,name+".csv.partial-*").Any();
            async Task Refuse<T>(MoneyCsvSnapshot sample,string name,Action<StatisticsExportProgress>? onPage=null,
                CancellationToken token=default) where T:Exception
            {
                var refused=false;
                try {await LedgerDataManagement.ExportMoneyCsvAsync(reader,sample,Destination(name),new Progress(p=>onPage?.Invoke(p)),token);}
                catch(T) {refused=true;}
                Verify(refused&&Clean(name),"Unexpected success or output left behind "+name);
            }
            var summary=new MoneyCsvSnapshot(sources,current,Utc,null,null);
            using(var cancelled=new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Refuse<OperationCanceledException>(summary,"pre-cancelled",token:cancelled.Token);
            }
            foreach(var item in new[]{summary,daily,new MoneyCsvSnapshot(new(Comparison,false),current,Utc,null,pair)})
            {
                using var stop=new CancellationTokenSource();
                await Refuse<OperationCanceledException>(item,"mid-cancel-"+item.Request.Kind,_=>stop.Cancel(),stop.Token);
            }
            await Refuse<InvalidOperationException>(summary with{Current=current with{Dataset=Guid.NewGuid()}},"other-source");
            await Refuse<InvalidOperationException>(summary with{Current=current with{Revision=Guid.NewGuid()}},"other-revision");
            await Refuse<InvalidOperationException>(summary with{Current=current with{Wallet=Wallet with{OwnerId=1}}},"wrong-wallet");
            await Refuse<InvalidOperationException>(summary with{Current=current with{Fence=long.MaxValue}},"future");
            await Refuse<ArgumentException>(daily with{Trend=chart with{TimeZone="Asia/Seoul"}},"wrong-calendar");
            await Refuse<ArgumentException>(daily with{Request=new(Trend,true,StatisticsPeriod.Month)},"wrong-period");
            await Refuse<ArgumentException>(daily with{Request=new(Trend,true,StatisticsPeriod.Day,FlowCause.ItemExchange)},"wrong-cause");
            await Refuse<ArgumentException>(daily with{Trend=chart.ForSource(Sale,true)},"filtered-input");
            await Refuse<ArgumentException>(summary with{Request=new(Comparison,true)},"no-comparison");
            await Refuse<InvalidDataException>(daily with{Current=all with{Sources=[]}},"bad-summary");
            var existing=Destination("prior");
            await File.WriteAllTextAsync(existing,"preserve this file");
            var blocked=false;
            try{await LedgerDataManagement.ExportMoneyCsvAsync(reader,summary,existing);}
            catch(IOException){blocked=true;}
            Verify(blocked&&await File.ReadAllTextAsync(existing)=="preserve this file"&&
                !Directory.EnumerateFiles(folder,"*.partial-*").Any(),"Existing CSV was overwritten or temporary file left behind.");

            Verify(browser.TryLoadWalletBalances(browser.State,StatisticsPeriod.Day),"Wallet preview setup failed.");
            await browser.PendingOperation;Reject(browser.State,sources);
            Verify(browser.TryCloseWalletBalances(browser.State),"Could not close wallet preview.");
            Verify(browser.TryLoadMoneyTrend(all,StatisticsPeriod.Day),"Could not prepare daily chart.");
            await browser.PendingOperation;
            var old=browser.State;
            Verify(browser.TryExportMoneyCsv(old,daily.Request,Destination("browser-cancel")),"Could not start cancellable CSV.");
            var job=browser.PendingOperation;
            Reject(old,sources);
            browser.Cancel();
            await job;
            Verify(Clean("browser-cancel")&&!browser.State.Busy&&browser.State.CsvProgress is null&&browser.State.Error is null&&
                ReferenceEquals(browser.State.MoneyTrend,old.MoneyTrend),"Cancellation damaged snapshot.");
            await browser.StopAsync();
            Reject(browser.State,sources);
            await Refuse<InvalidOperationException>(summary,"revision-change",_=>{
                using var db=SqliteRuntime.Open(path,false);
                SqliteRuntime.Execute(db,"UPDATE Metadata SET revision=$r WHERE id=1",("$r",Guid.NewGuid().ToString("N")));
            });
            Verify(!Directory.EnumerateFiles(folder,"*.partial-*").Any(),"Partial CSV remained after a failure.");
        }
        finally { await browser.StopAsync(); }
        var report=new{ Synthetic=true,Checks=checks,CsvFiles=files,Columns=44,FixedFence=true };
        await File.WriteAllTextAsync(Path.Combine(folder,"summary.json"),JsonSerializer.Serialize(report));
        Console.WriteLine(JsonSerializer.Serialize(report));
    }
}
