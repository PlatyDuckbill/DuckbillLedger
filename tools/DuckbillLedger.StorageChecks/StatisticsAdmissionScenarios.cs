using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class StatisticsAdmissionScenarios
{
    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"statistics-admission");Directory.CreateDirectory(folder);
        var character=new CharacterKey(GameRegion.Korea,9962);var session=new LedgerSession(Guid.NewGuid(),character);
        var wallet=new LedgerDomain("character",character.ContentId,2000);var gil=new AssetKey(AssetNamespace.Item,1);
        var path=Path.Combine(folder,"ledger.db");var at=DateTimeOffset.UtcNow.AddMinutes(-1);
        await using var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        foreach(var (seq,before,after) in new (long,long?,long)[]{(1,null,1000),(2,1000,1010)})
        {
            var original=new CaptureEnvelope(character,new(session.Id,"offline-statistics-admission",seq),at.AddTicks(seq),seq,"offline","Synthetic statistics request ownership",
                [new(wallet,1,before is null,true,[new(gil,"Gil",true,before,after)])],[]);
            if(writer.TryEnqueue(original)!=AdmissionResult.Accepted)throw new InvalidOperationException("Statistics admission fixture rejected.");
        }
        await writer.FlushAsync();var passed=0;
        void Verify(bool ok,string message){check(ok,message);passed++;}
        foreach(var quantities in new[]{false,true})
        {
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken userToken=default;
            var browser=new LedgerBrowser(saveAnnotation:async(_,_,token)=>{userToken=token;entered.TrySetResult();await release.Task;throw new OperationCanceledException();});
            try
            {
                var idle=browser.PendingOperation;
                Verify(!browser.TryLoadStatistics(null!,StatisticsPeriod.Day,quantities)&&ReferenceEquals(idle,browser.PendingOperation),"Unprepared statistics request started work.");
                browser.Open(path,character,LedgerPurpose.Offline);await browser.PendingOperation;
                var source=browser.State.Dashboard!;
                Verify(browser.State.Error is null&&source.Fence>0,"Statistics admission source not prepared.");
                Verify(!browser.TryLoadStatistics(source with{},StatisticsPeriod.Day,quantities)&&ReferenceEquals(browser.State.Dashboard,source),"Equal-value stale statistics DTO was admitted.");
                Verify(!browser.TryLoadStatistics(source,(StatisticsPeriod)999,quantities)&&browser.State.Error is null,"Invalid statistics period started a failing job.");
                Verify(browser.TryLoadStatistics(source,StatisticsPeriod.Day,quantities),"Matching statistics source rejected.");await browser.PendingOperation;
                Verify(PageMatches(browser.State,quantities,StatisticsPeriod.Day),"Admitted statistics crossed dataset/revision/fence.");
                var drawn = browser.State;
                browser.SaveAnnotation(browser.State.Rows[0],0,UserClassification.Other,"held synthetic operation, no write");
                var held=browser.PendingOperation;await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Verify(browser.State.Busy&&!userToken.IsCancellationRequested,"Synthetic user operation not held.");
                Verify(!browser.TryOpenRelatedHistory(drawn, drawn.MoneyFlow!.History(), HistoryOrigin.Dashboard) &&
                    !browser.TryOpenRelatedHistory(browser.State, drawn.MoneyFlow.History(), HistoryOrigin.Dashboard) &&
                    !browser.TryReturnFromHistory(browser.State), "History navigation replaced a held user operation.");
                Verify(!browser.TryMoveStatistics(drawn,quantities,StatisticsMove.First) &&
                    !browser.TryMoveStatistics(browser.State,quantities,StatisticsMove.First) &&
                    !browser.TryExportStatistics(browser.State,quantities,Path.Combine(folder,"held.csv")) &&
                    !browser.TryExportStatistics(drawn,quantities,Path.Combine(folder,"stale.csv")),
                    "Page or CSV operation cancelled a held action.");
                Verify(!browser.TryLoadStatistics(source,StatisticsPeriod.Week,quantities),"Automatic statistics cancelled a held user operation.");
                Verify(!browser.TryLoadStatistics(source,StatisticsPeriod.Month,quantities,refresh:true),"Refresh statistics cancelled a held user operation.");
                Verify(ReferenceEquals(held,browser.PendingOperation)&&!userToken.IsCancellationRequested&&browser.State.Busy,"Rejected statistics request mutated task ownership.");
                release.TrySetResult();await held;
                Verify(!browser.State.Busy&&browser.State.Error is null&&PageMatches(browser.State,quantities,StatisticsPeriod.Day),"Held operation lost prepared statistics.");
                Verify(browser.TryLoadStatistics(source,StatisticsPeriod.Week,quantities),"Busy rejection poisoned statistics retry.");await browser.PendingOperation;
                Verify(PageMatches(browser.State,quantities,StatisticsPeriod.Week),"Statistics retry changed saved source.");
                browser.Refresh();await browser.PendingOperation;var refreshed=browser.State.Dashboard!;idle=browser.PendingOperation;
                Verify(!ReferenceEquals(source,refreshed)&&refreshed.Fence==source.Fence,"Same-fence refresh fixture failed.");
                Verify(!browser.TryLoadStatistics(source,StatisticsPeriod.Day,quantities)&&ReferenceEquals(idle,browser.PendingOperation),"Old draw frame admitted after refresh.");
                Verify(browser.TryLoadStatistics(refreshed,StatisticsPeriod.Month,quantities,refresh:true),"Fresh statistics refresh rejected.");await browser.PendingOperation;
                Verify(PageMatches(browser.State,quantities,StatisticsPeriod.Month),"Statistics refresh used old dashboard fence.");
                browser.CreateOffline(Path.Combine(folder,"second-"+quantities));await browser.PendingOperation;var second=browser.State.Dashboard!;idle=browser.PendingOperation;
                Verify(!browser.TryLoadStatistics(refreshed,StatisticsPeriod.Day,quantities)&&ReferenceEquals(idle,browser.PendingOperation),"Old source admitted against another ledger.");
                Verify(browser.TryLoadStatistics(second,StatisticsPeriod.Day,quantities),"Matching replacement source rejected.");await browser.PendingOperation;
                Verify(PageMatches(browser.State,quantities,StatisticsPeriod.Day),"Replacement statistics crossed source identity.");
                var backup=Path.Combine(folder,"backup-"+quantities);browser.Backup(backup);await browser.PendingOperation;
                browser.PreviewRestore(backup);await browser.PendingOperation;var preview=browser.State.Restore;idle=browser.PendingOperation;
                Verify(!browser.TryOpenRelatedHistory(browser.State,browser.State.MoneyFlow!.History(),HistoryOrigin.Dashboard) &&
                    ReferenceEquals(idle,browser.PendingOperation) && ReferenceEquals(preview,browser.State.Restore),
                    "Wallet navigation replaced a restore preview.");
                Verify(!browser.TryMoveStatistics(browser.State,quantities,StatisticsMove.First) &&
                    !browser.TryExportStatistics(browser.State,quantities,Path.Combine(folder,"preview.csv")) &&
                    ReferenceEquals(idle,browser.PendingOperation),"Page or CSV operation displaced restore preview.");
                Verify(preview is not null&&!browser.TryLoadStatistics(browser.State.Dashboard!,StatisticsPeriod.Day,quantities)&&ReferenceEquals(idle,browser.PendingOperation)&&ReferenceEquals(preview,browser.State.Restore),"Statistics replaced restore preview.");
                browser.ClearRestorePreview();await browser.StopAsync();idle=browser.PendingOperation;
                Verify(!browser.TryMoveStatistics(browser.State,quantities,StatisticsMove.First) &&
                    !browser.TryExportStatistics(browser.State,quantities,Path.Combine(folder,"stopped.csv")) &&
                    ReferenceEquals(idle,browser.PendingOperation),"Stopped browser paged or exported.");
                Verify(!browser.TryLoadStatistics(browser.State.Dashboard!,StatisticsPeriod.Day,quantities)&&ReferenceEquals(idle,browser.PendingOperation),"Stopped browser restarted statistics.");
            }
            finally{release.TrySetResult();await browser.StopAsync();}
        }
        await File.WriteAllTextAsync(Path.Combine(folder,"summary.json"),JsonSerializer.Serialize(new{Synthetic=true,Checks=passed,Scope="Actual managed browser/SQLite,deterministic held read ownership,artifact-only backups/previews. No annotation write or restore apply/game/userDB."}));
    }

    private static bool PageMatches(LedgerBrowserState state,bool quantities,StatisticsPeriod period)
    {
        var source=state.Dashboard!;
        return quantities?state.QuantityStatistics is { } q&&q.Dataset==source.Dataset&&q.Revision==source.Revision&&q.Fence==source.Fence&&q.Period==period:
            state.Statistics is { } p&&p.Dataset==source.Dataset&&p.Revision==source.Revision&&p.Fence==source.Fence&&p.Period==period;
    }
}
