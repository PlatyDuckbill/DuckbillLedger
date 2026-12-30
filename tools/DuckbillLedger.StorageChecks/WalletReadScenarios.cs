using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class WalletReadScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea,9980);
    private static readonly LedgerDomain Wallet = new("character",Character.ContentId,2000);
    private static readonly AssetKey Gil = new(AssetNamespace.Item,1);

    private sealed record Position(int Prefix,int Column,string Mode,string? Marker,long Commit,DateTimeOffset Time);
    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var path=Path.Combine(root,"wallet-boundaries","ledger.db");
        var start=new DateTimeOffset(2026,1,2,0,0,0,TimeSpan.Zero);
        var zone=TimeZoneInfo.CreateCustomTimeZone("Fixture",TimeSpan.FromHours(9),"Fixture","Fixture");
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        var cases=new List<Position>();
        long sequence=0,epoch=0;
        var expectedFlows=new List<FlowLeg>();
        var flowsAt=start.AddDays(1);
        const int phases=3;
        await using(var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline))
        {
            void Save(DateTimeOffset time,DomainUpdate[] updates,FlowLeg[] flows)
            {
                if(writer.TryEnqueue(new(Character,new(session.Id,"wallet-ordinal",++sequence),time,sequence,
                    "synthetic","offline positions",[..updates],[..flows]))!=AdmissionResult.Accepted)
                    throw new InvalidOperationException("Rejected wallet ordinal fixture.");
            }
            foreach(var (prefix,column) in new[]{(0,0),(0,1),(1,0),(2,3),(3,0),(7,4)})
            foreach(var mode in new[]{"baseline","delta","rejected"})
            foreach(var unit in new string?[]{"true","false",null,"null","1","0","\"true\"","{}"})
            {
                var at=start.AddSeconds(cases.Count*3);
                epoch++;
                var baseline=mode=="baseline";
                if(!baseline)Save(at.AddTicks(-1),[new(Wallet,epoch,true,true,[new(Gil,"gil",true,null,50)])],[]);
                var updates=new List<DomainUpdate>();
                for(var i=0;i<prefix;i++)
                {
                    var bag=new LedgerDomain("character",Character.ContentId,i);
                    // Mix empty and non-empty updates. Empty baselines occupy one writer ordinal.
                    updates.Add(new(bag,epoch,true,true,i%2==0?[]:
                        [new(Gil,"same number in bag",true,null,7),new(new(AssetNamespace.Item,8),"bag",false,null,3)]));
                }
                var values=Enumerable.Range(0,column).Select(i=>new BalanceValue(
                    new(AssetNamespace.Item,(uint)i+2),"earlier",i%2==0,baseline?null:0,1)).ToList();
                values.Add(new(Gil,"target",unit!="false",baseline?null:50,67));
                values.Add(new(new(AssetNamespace.EventItem,1),"different asset",false,baseline?null:0,900));
                updates.Add(new(Wallet,epoch,baseline,mode!="rejected",[..values]));
                Save(at,[..updates],[]);
                cases.Add(new(prefix,column,mode,unit,sequence,at));
            }
            foreach(var kind in Enum.GetValues<FlowKind>())
            foreach(var quality in Enum.GetValues<Confidence>())
            foreach(var verified in new[]{true,false})
            foreach(var currency in new[]{true,false})
            foreach(var outflow in new[]{true,false})
            foreach(var cause in new[]{FlowCause.Unspecified,FlowCause.NpcSale,FlowCause.NpcPurchase})
            {
                var flow=new FlowLeg(Wallet,Gil,"sample",currency,kind,expectedFlows.Count+1,quality,verified,
                    "synthetic",outflow,Cause:cause);
                expectedFlows.Add(flow);
                Save(flowsAt,[],[flow]);
            }
            await writer.FlushAsync();
            check(writer.Status.Completed==sequence && writer.Status.LastCommit==sequence,"Fixture commit order changed.");
        }
        // Simulate legacy missing flags and non-boolean callers only inside the closed, generated database.
        using(var db=SqliteRuntime.Open(path,false))
        {
            using var transaction=new SqliteUnitOfWork(db);
            foreach(var p in cases.Where(p=>p.Marker is not ("true" or "false")))
            {
                var field=$"$.Updates[{p.Prefix}].Values[{p.Column}].IsCurrency";
                if(p.Marker is null)
                    SqliteRuntime.Execute(db,"UPDATE Observations SET payload=json_remove(payload,$field) WHERE commit_id=$id",
                        ("$field",field),("$id",p.Commit));
                else
                    SqliteRuntime.Execute(db,"UPDATE Observations SET payload=json_set(payload,$field,json($unit)) WHERE commit_id=$id",
                        ("$field",field),("$id",p.Commit),("$unit",p.Marker));
            }
            transaction.Commit();
        }
        var results=new List<string>();
        foreach(var p in cases)
        {
            var range=new HistoryRange(p.Time,p.Time.AddTicks(1));
            var s=await reader.MoneyFlowAsync(range,p.Commit);
            var t=await reader.MoneyTrendAsync(range,StatisticsPeriod.Day,zone,fence:p.Commit);
            var point=t.Points.Single();
            bool real=p.Marker=="true", unknown=p.Marker is not ("true" or "false");
            long? net=real&&p.Mode=="delta"?17L:null;
            if(s.ObservedNet!=net||s.BaselineValues!=(real&&p.Mode=="baseline"?1:0)||
                s.UnappliedValues!=(real&&p.Mode=="rejected"?1:0)||s.UnprovenQuantityValues!=(unknown?1:0)||
                s.GapRecords!=(p.Mode=="rejected"?1:0)||point.ObservedNet!=net||point.ComparedValues!=(net.HasValue?1:0)||
                point.BaselineValues!=s.BaselineValues||point.UnappliedValues!=s.UnappliedValues||
                point.UnprovenQuantityValues!=s.UnprovenQuantityValues||point.GapRecords!=s.GapRecords)
                results.Add($"Totals at {p}");
            var filter=s.History() with{QuantityRecordsOnly=true};
            var page=await reader.HistoryAsync(filter,fence:p.Commit);
            if(page.Items.Length!=(real||unknown?1:0)||page.Items.Any(i=>i.Commit!=p.Commit))results.Add($"History at {p}");
            var exact=filter with{MoneyScope=null,AssetCurrency=true};
            if((await reader.HistoryAsync(exact,fence:p.Commit)).Items.Length!=(real?1:0))results.Add($"Currency at {p}");
            if((await reader.HistoryAsync(exact with{AssetCurrency=false},fence:p.Commit)).Items.Length!=(p.Marker=="false"?1:0))
                results.Add($"Item at {p}");
        }
        check(cases.Count==6*phases*8 && results.Count==0,"Ordinal projection, totals and exact filters diverged. "+results.FirstOrDefault());
        var time=new HistoryRange(flowsAt,flowsAt.AddTicks(1));
        var all=new HistoryRange(start.AddHours(-1),time.ToUtc);
        var indexed=await reader.MoneyFlowAsync(all);
        var chart=await reader.MoneyTrendAsync(all,StatisticsPeriod.Day,zone);
        var indexedHistory=await reader.HistoryAsync(indexed.History() with{QuantityRecordsOnly=true});
        var indexedDashboard=await reader.DashboardAsync(indexed.History());
        check(indexed.Sources.Length==3&&indexed.ObservedNet==6*17&&indexed.UnappliedValues==6&&
            indexed.GapRecords==48&&indexed.UnprovenQuantityValues==108,"Aggregate lost a label, explicit source zero or unapplied wallet gap.");
        var initial=sequence-expectedFlows.Count;
        foreach(var cutoff in new[]{0,1,7,23,78,100,209,330,expectedFlows.Count})
        {
            var eligible=expectedFlows.Take(cutoff).Where(f=>f.IsCurrency&&f.QuantityVerified).ToArray();
            var classified=eligible.Where(f=>f.Kind is FlowKind.Acquisition or FlowKind.Expenditure &&
                f.Confidence is Confidence.Confirmed or Confidence.Estimated).ToArray();
            var unknown=eligible.Where(f=>f.Kind==FlowKind.Unknown||f.Confidence==Confidence.Unclassified);
            var expected=classified.GroupBy(f=>f.Cause).OrderBy(g=>g.Key).Select(g=>
            {
                long Sum(FlowKind kind,Confidence quality)=>g.Where(f=>f.Kind==kind&&f.Confidence==quality).Sum(f=>f.Quantity);
                return new MoneySourceRow(g.Key,Sum(FlowKind.Acquisition,Confidence.Confirmed),Sum(FlowKind.Expenditure,Confidence.Confirmed),
                    Sum(FlowKind.Acquisition,Confidence.Estimated),Sum(FlowKind.Expenditure,Confidence.Estimated));
            }).ToArray();
            var totals=await reader.MoneyFlowAsync(time,initial+cutoff);
            check(totals.Sources.SequenceEqual(expected)&&totals.ObservedNet is null&&
                totals.UnresolvedIn==unknown.Where(f=>!f.IsOutflow).Sum(f=>f.Quantity)&&
                totals.UnresolvedOut==unknown.Where(f=>f.IsOutflow).Sum(f=>f.Quantity),
                "Classified and unknown groups did not respect the exact source, unit, status or cutoff "+cutoff);
            var trend=await reader.MoneyTrendAsync(time,StatisticsPeriod.Week,zone,fence:initial+cutoff);
            var point=trend.Points.Single();
            check(point.FlowLegs==eligible.Length&&point.ObservedNet is null&&point.UnresolvedIn==totals.UnresolvedIn&&
                point.UnresolvedOut==totals.UnresolvedOut&&point.Amounts.Income(true)==totals.Income(true)&&
                point.Amounts.Expense(true)==totals.Expense(true)&&point.Amounts.Income(false)==totals.Income(false)&&
                point.Amounts.Expense(false)==totals.Expense(false),"Trend lost classified, unknown or internal evidence at "+cutoff);
        }
        check((await reader.MoneyFlowAsync(new(start.AddHours(-1),flowsAt))).Sources.IsEmpty&&
            (await reader.MoneyFlowAsync(new(flowsAt.AddTicks(1),flowsAt.AddDays(1)))).UnresolvedIn==0,
            "Half-open time interval leaked equal-timestamp money sources.");
        foreach(var drop in new[]{"domain","observed"})
        {
            using(var db=SqliteRuntime.Open(path,false))
            {
                if(drop=="domain")
                {
                    SqliteRuntime.Execute(db,"DROP INDEX ix_flow_domain");
                    SqliteRuntime.Execute(db,"DROP INDEX ix_quantity_domain");
                    SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_history_gap");
                }
                else SqliteRuntime.Execute(db,"DROP INDEX ix_observed");
            }
            var actual=await reader.MoneyFlowAsync(all);
            check(JsonSerializer.Serialize(actual)==JsonSerializer.Serialize(indexed),"Fallback summary changed without "+drop);
            var actualChart=await reader.MoneyTrendAsync(all,StatisticsPeriod.Day,zone);
            check(chart.Points.SequenceEqual(actualChart.Points)&&chart.Sources.SequenceEqual(actualChart.Sources),
                "Fallback chart changed without "+drop);
            var actualHistory=await reader.HistoryAsync(actual.History() with{QuantityRecordsOnly=true});
            check(actualHistory.Items.SequenceEqual(indexedHistory.Items)&&actualHistory.Next==indexedHistory.Next,
                "Fallback quantity history changed without "+drop);
            var dashboard=await reader.DashboardAsync(actual.History());
            check(dashboard.UnverifiedUpdates==indexedDashboard.UnverifiedUpdates&&dashboard.UnverifiedUpdates==6&&
                dashboard.UnconfirmedFlows==indexedDashboard.UnconfirmedFlows&&dashboard.Totals.SequenceEqual(indexedDashboard.Totals),
                "Fallback dashboard changed without "+drop);
        }
        var report=new{Synthetic=true,Positions=cases.Count,Legs=expectedFlows.Count,BoundaryFences=9,Fallbacks=2,Failures=results};
        await File.WriteAllTextAsync(Path.Combine(root,"wallet-boundaries","summary.json"),JsonSerializer.Serialize(report));
    }

    // Reuse the exact same four-session synthetic input for successive readers.
    // Only an artifact ID is accepted, never a character database or file path.
    public static async Task BenchmarkAsync(string root,string sample,string operation)
    {
        if(!System.Text.RegularExpressions.Regex.IsMatch(sample,@"\A[0-9]{8}-[0-9]{6}-[a-f0-9]{6}\z"))
            throw new ArgumentException("Use a generated money continuity measurement ID.");
        var folder=new DirectoryInfo(Path.GetFullPath(Path.Combine(root,"..",sample,"money-continuity-measurement")));
        var path=Path.Combine(folder.FullName,"ledger.db");
        var report=Path.Combine(folder.FullName,"timing.json");
        if(!folder.Exists || folder.LinkTarget is not null || folder.Parent!.LinkTarget is not null ||
            new FileInfo(path).LinkTarget is not null || !File.Exists(path) || new FileInfo(report).LinkTarget is not null ||
            !File.Exists(report) || folder.Parent.Parent!.FullName!=Path.GetFullPath(Path.Combine(root,"..")))
            throw new ArgumentException("Expected an offline money continuity benchmark.");
        using var metadata=JsonDocument.Parse(File.ReadAllBytes(report));
        using var db=SqliteRuntime.Open(path,true);
        LedgerSchema.Validate(db,Character,LedgerPurpose.Offline);
        var maximum=LedgerWriter.MaximumCommit(db);
        if(!metadata.RootElement.GetProperty("Synthetic").GetBoolean() || maximum!=metadata.RootElement.GetProperty("FinalCommit").GetInt64() ||
            SqliteRuntime.Long(db,"SELECT count(*) FROM Sessions WHERE clean=1")!=4)
            throw new InvalidDataException("Expected four clean offline sessions.");
        using var stream=File.OpenRead(path);
        var hash=Convert.ToHexString(await SHA256.HashDataAsync(stream));
        var earliest=LedgerReader.At(SqliteRuntime.Long(db,"SELECT min(observed) FROM Observations"));
        var latest=LedgerReader.At(SqliteRuntime.Long(db,"SELECT max(observed) FROM Observations"));
        var all=new HistoryRange(earliest.AddDays(-1),latest.AddDays(1));
        var week=new HistoryRange(latest.AddDays(-7),all.ToUtc);
        var empty=new HistoryRange(earliest.AddDays(-1),earliest);
        var mid=metadata.RootElement.GetProperty("Sessions")[2].GetProperty("Before").GetInt64();
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        var results=new List<object>();
        var zone=TimeZoneInfo.Utc;
        async Task Measure<T>(string name,Func<Task<T>> load,int repeats=1)
        {
            var times=new List<double>();var outputs=new HashSet<string>();
            for(var i=0;i<repeats;i++)
            {
                var timer=Stopwatch.StartNew();
                var data=await load();
                times.Add(timer.Elapsed.TotalMilliseconds);
                outputs.Add(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data))));
            }
            if(outputs.Count!=1)throw new InvalidOperationException("Output changed between reads.");
            var median=times.Order().ElementAt(times.Count/2);
            Console.WriteLine($"{name} {median:F2}ms");
            results.Add(new {Name=name,Ms=times,Median=median,Result=outputs.Single()});
            await File.WriteAllTextAsync(Path.Combine(root,operation switch{
                "--source-review-measure"=>"source-reads.json","--unresolved-review-measure"=>"unresolved-reads.json",_=>"wallet-reads.json"}),JsonSerializer.Serialize(
                new {Synthetic=true,Hash=hash,Sample=sample,Maximum=maximum,Results=results},new JsonSerializerOptions{WriteIndented=true}));
        }
        if (operation=="--source-review-measure")
        {
            var allSources=await reader.MoneyFlowAsync(all,maximum);
            var focus=allSources.Sources.MaxBy(row=>Math.Max(row.Income(true),row.Expense(true)))!.Cause;
            foreach (var (name,range,at) in new[]{("empty",empty,maximum),("week",week,maximum),("frozen",all,mid),("all",all,maximum)})
            {
                var totals=at==maximum&&range==all?allSources:await reader.MoneyFlowAsync(range,at);
                foreach(var source in name=="all"?allSources.Sources.Select(r=>r.Cause):new[]{focus})
                foreach(var estimates in name=="all"?new[]{false,true}:new[]{true})
                {
                    var filter=totals.History(source,estimates);
                    var full=totals.Sources.SingleOrDefault(row=>row.Cause==source)??new MoneySourceRow(source,0,0,0,0);
                    var expected=estimates?full:full with{EstimatedIncome=0,EstimatedExpense=0};
                    async Task<SourceGilReview> Read()
                    {
                        var result=await reader.SourceGilAsync(filter,at,totals.Dataset,totals.Revision);
                        if(result.Total!=expected||result.LargestIncreases.Length!=Math.Min(result.Increases,IGilReview.MaximumPerDirection)||
                            result.LargestDecreases.Length!=Math.Min(result.Decreases,IGilReview.MaximumPerDirection))
                            throw new InvalidOperationException("Source review and immutable dashboard disagree.");
                        return result;
                    }
                    var id=$"{name}-{source}-"+(estimates?"both":"confirmed");
                    await Measure(id,Read,3);
                }
            }
            return;
        }
        if (operation=="--unresolved-review-measure")
        {
            foreach (var (name,range,at) in new[]{("empty",empty,maximum),("week",week,maximum),("frozen",all,mid),("all",all,maximum)})
            {
                var totals=await reader.MoneyFlowAsync(range,at);
                var f=totals.UnresolvedHistory();
                async Task<UnresolvedGilReview> Review()
                {
                    var result=await reader.UnresolvedGilAsync(f,at,totals.Dataset,totals.Revision);
                    if (result.Total!=new UnresolvedGil(totals.UnresolvedIn,totals.UnresolvedOut) ||
                        result.LargestIncreases.Length!=Math.Min(UnresolvedGilReview.MaximumPerDirection,result.Increases) ||
                        result.LargestDecreases.Length!=Math.Min(UnresolvedGilReview.MaximumPerDirection,result.Decreases))
                        throw new InvalidOperationException("Review and dashboard disagree at "+name);
                    return result;
                }
                await Measure(name+"-review",Review,3);
                if (name is "empty" or "week") continue;
                (long Commit,UnresolvedGil? Amount)[]? original=null;
                await Measure(name+"-raw",async ()=>
                {
                    var page=await reader.HistoryAsync(f,fence:at,dataset:totals.Dataset,revision:totals.Revision);
                    if(page.Items.Any(row=>row.UnresolvedAmount is null))throw new InvalidOperationException("Missing unresolved amount.");
                    original=page.Items.Select(row=>(row.Commit,row.UnresolvedAmount)).ToArray();
                    return original.Select(p=>new {p.Commit,p.Amount}).ToArray();
                },3);
                await Measure(name+"-grouped",async ()=>
                {
                    var page=await reader.ActivitiesAsync(f,fence:at,dataset:totals.Dataset,revision:totals.Revision);
                    var compare=page.Items.Select(row=>(Commit:row.RootCommit,Amount:row.UnresolvedAmount)).ToArray();
                    if(!original!.SequenceEqual(compare))
                        throw new InvalidOperationException("Page amounts disagree at "+name);
                    return compare.Select(p=>new {p.Commit,p.Amount}).ToArray();
                },3);
            }
            return;
        }
        await Measure("empty",()=>reader.MoneyFlowAsync(empty),3);
        await Measure("week",()=>reader.MoneyFlowAsync(week),3);
        await Measure("all",()=>reader.MoneyFlowAsync(all),3);
        await Measure("frozen",()=>reader.MoneyFlowAsync(all,mid));
        await Measure("month-chart",()=>reader.MoneyTrendAsync(all,StatisticsPeriod.Month,zone),3);
        await Measure("week-chart",()=>reader.MoneyTrendAsync(week,StatisticsPeriod.Day,zone),3);
        await Measure("frozen-chart",()=>reader.MoneyTrendAsync(all,StatisticsPeriod.Month,zone,fence:mid));
        var money=await reader.MoneyFlowAsync(all);
        await Measure("dashboard",()=>reader.DashboardAsync(new(all)));
        await Measure("recent",()=>reader.HistoryAsync(new(all)));
        await Measure("wallet-history",()=>reader.HistoryAsync(money.History()));
        await Measure("unresolved",()=>reader.HistoryAsync(money.UnresolvedHistory()));
        await Measure("grouped",()=>reader.ActivitiesAsync(new(all)));
        await Measure("grouped-wallet",()=>reader.ActivitiesAsync(money.History()));
    }
}
