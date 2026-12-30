using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyContinuityScenarios
{
    private static readonly CharacterKey Character=new(GameRegion.Korea,9980);
    private static readonly LedgerDomain Wallet=new("character",Character.ContentId,2000);
    private static readonly AssetKey Gil=new(AssetNamespace.Item,1);

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset current=DateTimeOffset.UtcNow.AddMinutes(10);
        public override TimeZoneInfo LocalTimeZone=>TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow()=>current;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>current.UtcTicks;
        public void Step()=>current=current.AddSeconds(3);
    }

    private static CharacterRecordingStatus Live(LedgerWorkspace w)=>
        new(RecordingPhase.Ready,w.Session,w.DatabasePath,w.Status,null,null);

    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"money-continuity");
        var path=Path.Combine(folder,"ledger.db");
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var clock=new Clock();
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding=false;
        var hooks=new LedgerWriteHooks{BeforeTransaction=()=>{
            if(!Volatile.Read(ref holding))return;
            entered.TrySetResult();release.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }};
        await using var writer=await LedgerWorkspace.OpenForChecksAsync(path,session,LedgerPurpose.Character,null,hooks);
        var browser=new LedgerBrowser(defaultMonths:6,timeProvider:clock);
        long sequence=0;
        async Task Save(long? before,long after)
        {
            var q=new CaptureEnvelope(Character,new(session.Id,CharacterInventoryProjector.Source,++sequence),
                clock.GetUtcNow().AddMilliseconds(-1),clock.GetTimestamp(),"offline","continuity",
                [new(Wallet,1,before is null,true,[new(Gil,"Gil",true,before,after)])],[]);
            if(writer.TryEnqueue(q)!=AdmissionResult.Accepted)throw new InvalidOperationException("Continuity fixture rejected.");
            await writer.FlushAsync();
        }
        try
        {
            await Save(null,1000);
            browser.Open(path,Character,LedgerPurpose.Character);await browser.PendingOperation;
            browser.RefreshLiveView(Live(writer));await browser.PendingOperation;
            var lost=new List<string>();
            long balance=1000;
            foreach(var view in new[]{"comparison","wallet","older-chart"})
            {
                clock.Step();
                browser.Refresh();await browser.PendingOperation;
                var loaded=view switch{
                    "comparison"=>browser.TryLoadMoneyComparison(browser.State),
                    "wallet"=>browser.TryLoadWalletBalances(browser.State,StatisticsPeriod.Day),
                    _=>browser.TryLoadMoneyTrend(browser.State.MoneyFlow!,StatisticsPeriod.Day)};
                await browser.PendingOperation;
                if(view=="older-chart")
                {
                    loaded&=browser.TryNextMoneyTrend(browser.State);
                    await browser.PendingOperation;
                }
                check(loaded&&browser.State.Error is null,"Could not prepare "+view);
                var prepared=browser.State;
                check(prepared.InspectingMoney && browser.MoneyDashboardStatus(Live(writer)).Mode==MoneyDashboardMode.Inspecting,
                    "Dashboard and holdings disagree on pinning "+view);
                clock.Step();await Save(balance,balance+1);balance++;
                check(!browser.RefreshMoneyDashboard(Live(writer))&&browser.MoneyDashboardStatus(Live(writer)).PendingSavedChanges,
                    "Dashboard refreshed a pinned page or hid the pending commit.");
                var moved=browser.RefreshLiveView(Live(writer));await browser.PendingOperation;
                if(moved||!ReferenceEquals(prepared,browser.State))lost.Add(view);
            }
            Volatile.Write(ref holding,true);
            writer.ReportGap(session,[Wallet],"synthetic lost interval");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var pending=writer.Status;
            var signal=pending.PendingGapSignals;
            var proof=new{Synthetic=true,Lost=lost,pending.Completed,pending.Accepted,pending.Pending,pending.GapCount,PendingGapSignals=signal};
            Console.WriteLine(JsonSerializer.Serialize(proof));
            await File.WriteAllTextAsync(Path.Combine(folder,"inspection.json"),JsonSerializer.Serialize(proof));
            release.TrySetResult();
            await writer.FlushAsync();
            check(lost.Count==0,"A secondary live tab replaced pinned money inspections.");
            check(signal==1 && pending.HasPendingWrites && pending.Completed==pending.Accepted && pending.Pending==0,
                "No visibility into pending gap persistence.");
            check(writer.Status.PendingGapSignals==0&&!writer.Status.HasPendingWrites&&writer.Status.GapCount==1,
                "A committed signal remained pending.");
            var pinned=browser.State;
            check(!browser.TryFollowMoneyDashboard(pinned with{})&&ReferenceEquals(pinned,browser.State),
                "Stale dashboard action displaced a pinned inspection.");
            check(browser.TryNextMoneyTrend(pinned,true),"Failed to close earlier chart.");
            await browser.PendingOperation;
            check(!browser.State.InspectingMoney&&browser.RefreshLiveView(Live(writer)),"Returning to latest chart still blocked refreshed holdings.");
            await browser.PendingOperation;
            var afterGap=browser.State;
            check(afterGap.MoneyFlow is {GapRecords:1,BalanceCoverage:DomainCoverage.Gap}&&
                afterGap.Dashboard!.Fence==writer.Status.LastCommit,"Releasing the pin hid pending changes or gaps.");
            clock.Step();
            await Save(null,2000);
            check(browser.RefreshMoneyDashboard(Live(writer)),"Committed baseline did not trigger a dashboard refresh.");
            await browser.PendingOperation;
            check(browser.State.MoneyFlow is {GapRecords:1,LastBalance:2000,BalanceCoverage:DomainCoverage.LastKnown}&&
                browser.State.MoneyFlow.Income(true)==0,"Recovery baseline cleared the gap or created income.");
            var stopped=new CharacterRecordingStatus(RecordingPhase.Stopped,default,null,null,
                new(session,path,writer.Status with {Accepting=false,CleanShutdown=false}),null);
            check(browser.MoneyDashboardStatus(stopped).Mode==MoneyDashboardMode.Interrupted,"Unclean end labeled as saved.");
            var queued=stopped with{LastClosed=new(session,path,writer.Status with{CleanShutdown=true,PendingGapSignals=1})};
            check(browser.MoneyDashboardStatus(queued).Mode==MoneyDashboardMode.Interrupted,"Outstanding gaps labeled as saved.");
            var clean=stopped with{LastClosed=new(session,path,writer.Status with{Accepting=false,CleanShutdown=true})};
            check(browser.MoneyDashboardStatus(clean).Mode==MoneyDashboardMode.Stopped,"Normal stop labeled as incomplete.");
            check(browser.MoneyDashboardStatus(stopped with{LastClosed=new(session,path+"-elsewhere",writer.Status)}).Mode==MoneyDashboardMode.Unavailable,
                "Confused another closed recording with this wallet.");
            check(browser.TryFollowMoneyDashboard(browser.State),"Current follow action unavailable.");
            await browser.PendingOperation;
            check(browser.State.UsesDefaultPeriod&&browser.State.Error is null,"Could not restore current period.");
            await CoalescedSignals(folder,check);
            await InterruptedSignals(folder,check);
        }
        finally {release.TrySetResult();await browser.StopAsync();}
    }

    private static async Task InterruptedSignals(string folder,Action<bool,string> check)
    {
        var path=Path.Combine(folder,"interrupted","ledger.db");
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var failed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts=0;
        var hooks=new LedgerWriteHooks{BeforeTransaction=()=>
        {
            if(Interlocked.Increment(ref attempts)==2)
            {
                failed.TrySetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            }
            throw new IOException("Synthetic unwritable file");
        }};
        var writer=await LedgerWorkspace.OpenForChecksAsync(path,session,LedgerPurpose.Offline,
            new(ShutdownMilliseconds:40),hooks);
        try
        {
            check(writer.ReportGap(session,[Wallet],"before fault")==AdmissionResult.Accepted,"First signal rejected.");
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(writer.Status is {Pending:0,PendingGapSignals:1,Availability:LedgerAvailability.Unavailable,Error:not null},
                "The failed transaction did not preserve pending state.");
            check(writer.ReportGap(session,[Wallet],"during fault")==AdmissionResult.Accepted && writer.Status is
                {PendingGapSignals:2,GapCount:2,Availability:LedgerAvailability.Unavailable,Error:not null},
                "A new gap hid a storage failure.");
            var pending=writer.FlushAsync();
            var stop=writer.DisposeAsync();
            release.TrySetResult();
            await stop;
            var faulted=false;
            try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); } catch(IOException) { faulted=true; }
            check(faulted && writer.Status is {CleanShutdown:false,Accepting:false,HasPendingWrites:true,
                PendingGapSignals:2,LastCommit:0,Availability:LedgerAvailability.Unavailable},
                "Pending control signals were reported as saved on failed shutdown.");
        }
        finally { release.TrySetResult();await writer.DisposeAsync(); }
        await using var recovered=await LedgerWorkspace.OpenAsync(path,new(Guid.NewGuid(),Character),LedgerPurpose.Offline);
        check(recovered.Status is {LastCommit:1,GapCount:1,PendingGapSignals:0,HasPendingWrites:false,Availability:LedgerAvailability.Gap},
            "A prior unclean session must not carry unsaved counts into its replacement.");
        var now=DateTimeOffset.UtcNow;
        var current=await new LedgerReader(path,Character,LedgerPurpose.Offline).MoneyFlowAsync(new(now.AddDays(-1),now.AddDays(1)));
        check(current is {GapRecords:1,LastBalance:null,ObservedNet:null,BaselineValues:0} && current.Income(true)==0 && current.Expense(true)==0,
            "Unclean restart fabricated a quantity or lost the global gap.");
    }

    private static async Task CoalescedSignals(string folder,Action<bool,string> check)
    {
        var path=Path.Combine(folder,"queue","ledger.db");
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var started=Enumerable.Range(0,3).Select(_=>new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var gates=Enumerable.Range(0,3).Select(_=>new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var block=0;
        var hooks=new LedgerWriteHooks{BeforeTransaction=()=>
        {
            var index=Interlocked.Increment(ref block)-1;
            if(index>=gates.Length)return;
            started[index].TrySetResult();
            gates[index].Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }};
        await using var writer=await LedgerWorkspace.OpenForChecksAsync(path,session,LedgerPurpose.Offline,
            new(QueueCapacity:1,BatchSize:1),hooks);
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        var at=DateTimeOffset.UtcNow.AddMinutes(-5);
        var range=new HistoryRange(at.AddDays(-1),at.AddDays(1));
        var baseline=new CaptureEnvelope(Character,new(session.Id,CharacterInventoryProjector.Source,1),at,1,
            "offline","baseline",[new(Wallet,1,true,true,[new(Gil,"Gil",true,null,1000)])],[]);
        var log=new CauseLog(new(session.Id,CauseLogContracts.LogSource,2),Guid.NewGuid(),2246,CauseActor.Local,
            Gil,12000,0,at,2);
        try
        {
            check(writer.TryEnqueue(baseline)==AdmissionResult.Accepted,"Initial capture rejected.");
            await started[0].Task.WaitAsync(TimeSpan.FromSeconds(10));
            check(writer.Status is {Pending:1,PendingGapSignals:0,HasPendingWrites:true,Completed:0},
                "Original write not visible in progress.");
            check(writer.TryEnqueue(new(Character,log.Id,at,2,"cause-log/v1",JsonSerializer.Serialize(log),[],[]))==AdmissionResult.QueueFull&&
                writer.Status is {Rejected:1,GapCount:0,PendingGapSignals:0},"Dropped log became a quantity gap.");
            check(writer.TryEnqueue(baseline with{Id=baseline.Id with{Sequence=3}})==AdmissionResult.QueueFull&&
                writer.Status is {Rejected:2,GapCount:1,PendingGapSignals:1},"Capture overflow did not expose its pending gap.");
            void Gap(int i)
            {
                check(writer.ReportGap(session,[Wallet,Wallet],"coverage "+i)==AdmissionResult.Accepted,
                    "Separate control plane rejected a coverage gap.");
            }
            Gap(1);Gap(2);
            var first=writer.FlushAsync();
            check(!first.IsCompleted&&writer.Status is {PendingGapSignals:3,GapCount:3},"Flush forgot queued coverage.");
            gates[0].TrySetResult();
            await started[1].Task.WaitAsync(TimeSpan.FromSeconds(10));
            check(!first.IsCompleted&&writer.Status is {Pending:0,PendingBytes:0,PendingGapSignals:3,LastCommit:1,HasPendingWrites:true},
                "Committed observation incorrectly drained independent gaps.");
            var view=await reader.MoneyFlowAsync(range);
            check(view is {GapRecords:0,LastBalance:1000,BalanceCoverage:DomainCoverage.LastKnown},"Uncommitted coverage changed stored history.");
            Gap(3);Gap(4);
            var second=writer.FlushAsync();
            check(writer.Status.PendingGapSignals==5,"In-flight gap generation replaced later signals.");
            gates[1].TrySetResult();
            await Task.WhenAll(started[2].Task,first).WaitAsync(TimeSpan.FromSeconds(10));
            check(!second.IsCompleted&&writer.Status is {LastCommit:2,PendingGapSignals:2,GapCount:5,HasPendingWrites:true},
                "Completion released the next signal generation early.");
            var half=await reader.MoneyFlowAsync(range);
            check(half is {GapRecords:1,BalanceCoverage:DomainCoverage.Gap},"First persisted gap not reflected.");
            gates[2].TrySetResult();
            await second.WaitAsync(TimeSpan.FromSeconds(10));
            check(writer.Status is {Pending:0,PendingGapSignals:0,HasPendingWrites:false,GapCount:5,LastCommit:3,Rejected:2},
                "Final pending counts or rejections lost.");
            var saved=await reader.HistoryAsync(new(range,GapsOnly:true));
            check(saved.Items.Length==2&&saved.Items.Any(i=>i.Evidence.Contains("gap_signals=3"))&&
                saved.Items.Any(i=>i.Evidence.Contains("gap_signals=2")),"Merged signals mistaken for five separate records.");
            var prior=await reader.MoneyFlowAsync(range,view.Fence,view.Dataset,view.Revision);
            check(prior.GapRecords==0&&prior.LastBalance is null,"Frozen range gained a later gap or mutable balance.");
            check(writer.TryEnqueue(baseline with{Id=baseline.Id with{Sequence=4},ObservedAt=at.AddMinutes(6),MonotonicTicks=4,
                Updates=[new(Wallet,2,true,true,[new(Gil,"Gil",true,null,0)])]})==AdmissionResult.Accepted,"Rebaseline not admitted.");
            await writer.FlushAsync();
            var recovered=await reader.MoneyFlowAsync(range);
            check(recovered is {LastBalance:0,BalanceCoverage:DomainCoverage.LastKnown,GapRecords:2,BaselineValues:2,ObservedNet:null}
                && recovered.Income(true)==0 && recovered.Expense(true)==0,"Recorded zero or history lost on recovery.");
        }
        finally {foreach(var gate in gates)gate.TrySetResult();}
    }
}
