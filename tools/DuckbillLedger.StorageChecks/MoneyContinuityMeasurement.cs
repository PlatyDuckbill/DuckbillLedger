using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyContinuityMeasurement
{
    private sealed class FenceProgress : IProgress<StatisticsExportProgress>
    {
        public readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Pages;
        public void Report(StatisticsExportProgress page)
        {
            Pages = page.PagesRead;
            if (Pages != 1) return;
            First.TrySetResult();
            Continue.Task.WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
        }
    }

    public static async Task RunAsync(string root, int changes, Action<bool,string> check)
    {
        const int sessions=4, batch=500;
        if (changes is < 4000 or > 100000 || changes % (sessions*batch*2) != 0) throw new ArgumentOutOfRangeException(nameof(changes));
        var folder=Path.Combine(root,"money-continuity-measurement");
        var path=Path.Combine(folder,"ledger.db");
        var character=new CharacterKey(GameRegion.Korea,9980);
        var wallet=new LedgerDomain("character",character.ContentId,2000);
        var gil=new AssetKey(AssetNamespace.Item,1);
        var reader=new LedgerReader(path,character,LedgerPurpose.Offline);
        var end=DateTimeOffset.UtcNow;
        var start=end.AddMinutes(-changes*5L-1440);
        var range=new HistoryRange(start.AddDays(-1),end.AddDays(2));
        var clock=Stopwatch.StartNew();
        using var process=Process.GetCurrentProcess();
        var cpu=process.TotalProcessorTime;
        var checkpoints=new List<object>();
        long balance=5000000, income=0, expense=0, confirmedIn=0, confirmedOut=0, unknownIn=0, unknownOut=0;
        long peakBytes=0,peakPending=0,accepted=0,late=0,totalGaps=0;
        var logical=0;
        for (var index=0;index<sessions;index++)
        {
            var session=new LedgerSession(Guid.NewGuid(),character);
            var matcher=new CharacterCauseMatcher(1000);
            matcher.Begin(session);
            var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
            var sessionStart=clock.Elapsed.TotalSeconds;
            var expectedGap=totalGaps;
            long sequence=0,epoch=1;
            void Queue(CaptureEnvelope e)
            {
                if(writer.TryEnqueue(e)!=AdmissionResult.Accepted)throw new InvalidOperationException("Synthetic continuity queue rejected data.");
                var status=writer.Status;
                peakPending=Math.Max(peakPending,status.Pending);
                peakBytes=Math.Max(peakBytes,status.PendingBytes);
            }
            void Baseline()
            {
                Queue(new(character,new(session.Id,CharacterInventoryProjector.Source,++sequence),start.AddMinutes(5L*logical).AddTicks(1),
                    logical*300000L+1,"current-view","offline baseline",[new(wallet,epoch,true,true,[new(gil,"Gil",true,null,balance)])],[]));
            }
            long beforeFence=0,afterFence=0;int pages=0;
            double exportMs=0;
            try
            {
                if(index!=0)
                {
                    var reopened=await reader.MoneyFlowAsync(range);
                    check(reopened.LastBalance==balance&&reopened.BalanceCoverage!=DomainCoverage.LastKnown&&
                        reopened.Income(true)==income&&reopened.Expense(true)==expense,"A new session lost previous history or inherited current coverage.");
                }
                Baseline();
                for (var offset=0;offset<changes/sessions;offset+=batch)
                {
                    if(offset==changes/sessions/2)
                    {
                        check(writer.ReportGap(session,[wallet],"synthetic coverage break")==AdmissionResult.Accepted,"Gap rejected.");
                        await writer.FlushAsync();
                        totalGaps++;epoch++;Baseline();
                    }
                    var delayed=new List<(CaptureEnvelope Raw,CaptureEnvelope Flow,long Amount)>();
                    for (var i=0;i<batch;i++)
                    {
                        var n=++logical;
                        var at=start.AddMinutes(5L*n);
                        var mono=300000L*n;
                        var amount=n%97+1L;
                        var outward=(n&1)==0;
                        var delta=outward?-amount:amount;
                        var later=n%20==1;
                        var quality=later||n%7==0?Confidence.Unclassified:n%3==0?Confidence.Estimated:Confidence.Confirmed;
                        var kind=quality==Confidence.Unclassified?FlowKind.Unknown:outward?FlowKind.Expenditure:FlowKind.Acquisition;
                        var cause=quality==Confidence.Unclassified?FlowCause.Unspecified:outward?FlowCause.NpcPurchase:FlowCause.NpcSale;
                        var q=new CaptureEnvelope(character,new(session.Id,CharacterInventoryProjector.Source,++sequence),
                            at,mono,"current-view","synthetic quantity",
                            [new(wallet,epoch,false,true,[new(gil,"Gil",true,balance,balance+delta)])],
                            [new(wallet,gil,"Gil",true,kind,amount,quality,true,"offline",outward,Cause:cause)]);
                        Queue(q);balance+=delta;
                        if(quality==Confidence.Unclassified) {if(outward)unknownOut+=amount;else unknownIn+=amount;}
                        else {if(outward)expense+=amount;else income+=amount;}
                        if(quality==Confidence.Confirmed){if(outward)confirmedOut+=amount;else confirmedIn+=amount;}
                        if(!later)continue;
                        var log=new CauseLog(new(session.Id,CauseLogContracts.LogSource,n),Guid.NewGuid(),2246,CauseActor.Local,gil,amount,0,at,mono);
                        matcher.AddQuantity(q);matcher.AddLog(log);
                        var flow=matcher.Advance(mono+4000).Single();
                        delayed.Add((new(character,log.Id,at,mono,"cause-log/v1",JsonSerializer.Serialize(log),[],[]),flow,amount));
                    }
                    await writer.FlushAsync();
                    check(writer.Status.Completed==writer.Status.Accepted&&!writer.Status.HasPendingWrites&&writer.Status.PendingBytes==0,
                        "Flush did not settle accepted captures.");
                    var progress=new FenceProgress();
                    var output=Path.Combine(folder,$"daily-{index+1}.csv");
                    MoneyFlowSnapshot? prior=null;
                    Task<long>? job=null;
                    var timer=Stopwatch.StartNew();
                    try
                    {
                        if (offset==0)
                        {
                            prior=await reader.MoneyFlowAsync(range);
                            beforeFence=prior.Fence;
                            check(prior.LastBalance==balance && prior.ObservedNet==balance-5000000 &&
                                prior.Income(true)==income && prior.Expense(true)==expense &&
                                prior.UnresolvedIn==unknownIn && prior.UnresolvedOut==unknownOut,
                                "Before the delayed logs, unclassified quantities or original totals changed.");
                            var chart=await reader.MoneyTrendAsync(range,StatisticsPeriod.Day,TimeZoneInfo.Utc,
                                fence:prior.Fence,dataset:prior.Dataset,revision:prior.Revision);
                            var daily=new MoneyCsvSnapshot(new(MoneyCsvKind.Trend,true,StatisticsPeriod.Day),prior,TimeZoneInfo.Utc,chart,null);
                            timer.Restart();
                            job=Task.Run(()=>LedgerDataManagement.ExportMoneyCsvAsync(reader,daily,output,progress));
                            if(await Task.WhenAny(job,progress.First.Task)==job)await job;
                            check(progress.First.Task.IsCompleted && !job.IsCompleted,"CSV did not wait between its first page and publication.");
                        }

                        foreach(var entry in delayed)
                        {
                            Queue(entry.Raw); Queue(entry.Flow);
                            late++;income+=entry.Amount;unknownIn-=entry.Amount;
                        }
                        await writer.FlushAsync();
                    }
                    finally { progress.Continue.TrySetResult(); }
                    if(job!=null && prior!=null)
                    {
                        var count=await job;
                        pages=progress.Pages;
                        exportMs=timer.Elapsed.TotalMilliseconds;
                        afterFence=writer.Status.LastCommit;
                        check(afterFence==beforeFence+2*delayed.Count,"Delayed records not durable by CSV release.");
                        var file=MoneyHistoryScenarios.Csv(output);
                        var data=file.Skip(1).Select(line=>file[0].Zip(line).ToDictionary(p=>p.First,p=>p.Second)).ToArray();
                        var totals=data.Where(r=>r["scope"]=="Wallet").ToArray();
                        long Sum(string field)=>totals.Where(r=>r[field]!="").Sum(r=>long.Parse(r[field],System.Globalization.CultureInfo.InvariantCulture));
                        check(data.LongLength==count && totals.Length>0 && data.All(r=>r["fence"]==beforeFence.ToString(System.Globalization.CultureInfo.InvariantCulture)) &&
                            Sum("income")==prior.Income(true) && Sum("expense")==prior.Expense(true) && Sum("observed_net")==prior.ObservedNet &&
                            Sum("unresolved_in")==prior.UnresolvedIn && Sum("unresolved_out")==prior.UnresolvedOut &&
                            Sum("gaps")==prior.GapRecords,"Concurrent late classification changed the saved report.");
                        var first=beforeFence-batch+1;
                        var previous=await reader.DetailAsync(first,fence:prior.Fence);
                        var current=await reader.DetailAsync(first);
                        check(previous.SavedCauses.Length==0 && current.SavedCauses.Length==1 &&
                            current.SavedCauses[0].Logs.Single().RecordedCauseLog is not null,
                            "Old detail leaked later evidence or refreshed detail omitted the original log.");
                    }
                }
                accepted+=changes/sessions+2+changes/sessions/10;
                var state=writer.Status;
                check(state.Accepted==changes/sessions+2+changes/sessions/10 && state.Completed==state.Accepted && state.Rejected==0 &&
                    !state.HasPendingWrites && state.GapCount==totalGaps-expectedGap && state.LastCommit==accepted+totalGaps,
                    "Session did not drain through its expected commit.");
            }
            finally { await writer.DisposeAsync(); }
            check(writer.Status.CleanShutdown,"Session did not shut down cleanly.");
            var readTime=Stopwatch.StartNew();
            var closed=await reader.MoneyFlowAsync(range);
            var readMs=readTime.Elapsed.TotalMilliseconds;
            check(closed.Income(true)==income && closed.Expense(true)==expense && closed.UnresolvedIn==unknownIn && closed.UnresolvedOut==unknownOut &&
                closed.Income(false)==confirmedIn && closed.Expense(false)==confirmedOut &&
                closed.ObservedNet==income-expense+unknownIn-unknownOut && closed.ObservedNet==balance-5000000 && closed.LastBalance==balance,
                "Saved quantities, confirmed or estimated classifications and unresolved totals did not reconcile.");
            check(closed.BaselineValues==2*(index+1) && closed.GapRecords==totalGaps && closed.UnappliedValues==0 &&
                closed.UnprovenQuantityValues==0 && closed.Fence==accepted+totalGaps,"Baseline, gap or commit coverage drift.");
            process.Refresh();
            checkpoints.Add(new {Session=index+1,Changes=logical,Accepted=accepted,LateClassifications=late,Gaps=totalGaps,
                closed.Fence,Balance=balance,closed.ObservedNet,Income=income,Expense=expense,ConfirmedIncome=confirmedIn,ConfirmedExpense=confirmedOut,
                closed.UnresolvedIn,closed.UnresolvedOut,Before=beforeFence,After=afterFence,CsvPages=pages,CsvWithWriteMs=exportMs,ReadMs=readMs,
                ElapsedSeconds=clock.Elapsed.TotalSeconds-sessionStart,ManagedBytes=GC.GetTotalMemory(false),process.WorkingSet64});
        }
        var result=new {Synthetic=true,WallSeconds=clock.Elapsed.TotalSeconds,CpuSeconds=(process.TotalProcessorTime-cpu).TotalSeconds,
            FileBytes=new FileInfo(path).Length,Changes=changes,IntervalMinutes=5,Accepted=accepted,GapRows=totalGaps,FinalCommit=accepted+totalGaps,
            DelayedClassifications=late,PeakPending=peakPending,PeakPendingBytes=peakBytes,Sessions=checkpoints};
        await File.WriteAllTextAsync(Path.Combine(folder,"timing.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
    }
}
