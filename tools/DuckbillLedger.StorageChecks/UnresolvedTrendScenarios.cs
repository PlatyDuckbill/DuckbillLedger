using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class UnresolvedTrendScenarios
{
    private sealed class Clock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 6, 2, 20, 0, 0, TimeSpan.Zero);
    }

    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var folder=Path.Combine(root,"unresolved-trend");
        var path=Path.Combine(folder,"ledger.db");
        var character=new CharacterKey(GameRegion.Korea,9984);
        var session=new LedgerSession(Guid.NewGuid(),character);
        var wallet=new LedgerDomain("character",character.ContentId,2000);
        var other=new LedgerDomain("character",character.ContentId,1);
        var gil=new AssetKey(AssetNamespace.Item,1);
        var start=new DateTimeOffset(2026,1,1,2,0,0,TimeSpan.Zero);
        var range=new HistoryRange(start,start.AddDays(146));
        var browser=new LedgerBrowser(timeProvider:new Clock());
        await using var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        var items=new List<(long Id,DateTimeOffset At,long Up,long Down)>();
        long next=0;
        void Save(DateTimeOffset at,long up,long down)
        {
            var id=++next;
            FlowLeg Entry(long n,bool outgoing=false)=>new(wallet,gil,"Gil",true,FlowKind.Unknown,n,
                Confidence.Unclassified,true,"offline unresolved trend",IsOutflow:outgoing);
            var flows=new List<FlowLeg>{
                Entry(999991) with{Domain=other},Entry(999992,true) with{IsCurrency=false},
                Entry(999993) with{QuantityVerified=false},Entry(999994) with{Asset=new(AssetNamespace.EventItem,1)},
                Entry(500) with{Kind=FlowKind.Acquisition,Confidence=Confidence.Estimated,Cause=FlowCause.GilObtained},
                Entry(250,true) with{Kind=FlowKind.Expenditure,Confidence=Confidence.Confirmed,Cause=FlowCause.NpcPurchase}};
            if(up>0)flows.Add(Entry(up));
            if(down>0)flows.Add(Entry(down,true));
            if(writer.TryEnqueue(new(character,new(session.Id,"trend84",id),at,id,"offline","interval test",[],[..flows]))
                !=AdmissionResult.Accepted)throw new InvalidOperationException("Could not enqueue unresolved chart sample.");
            if((up>0||down>0)&&at>=range.FromUtc&&at<range.ToUtc)items.Add((id,at,up,down));
        }
        Save(start.AddTicks(-1),9999999,0);
        Save(start,88,0);
        Save(start.AddDays(11),0,89);
        var cutoff=start.AddDays(19).Date;
        var split=new DateTimeOffset(cutoff,TimeSpan.Zero);
        Save(split,500,500);
        Save(split.AddTicks(-1),0,5000);
        Save(start.AddDays(100),0,0);
        Save(start.AddDays(105),1,0);
        Save(start.AddDays(106),1,0);
        var lateAt=range.ToUtc.AddTicks(-1);
        Save(lateAt,0,104);
        Save(lateAt,2300,1700);
        Save(range.ToUtc,0,9999999);
        await writer.FlushAsync();
        var initialFence=next;
        var originalFilter=new HistoryFilter(range,72,other.ToString());
        var visits=0;var rejected=0;var windows=0;var routes=new List<object>();
        try
        {
            browser.Open(path,character,LedgerPurpose.Offline);await browser.PendingOperation;
            browser.Refresh(originalFilter,false);await browser.PendingOperation;
            var original=browser.State;
            var money=original.MoneyFlow!;
            check(original.Error is null && money.Fence==initialFence && money.UnresolvedIn==items.Sum(r=>r.Up) &&
                money.UnresolvedOut==items.Sum(r=>r.Down),"Full wallet unresolved amounts crossed a clipped boundary or inherited a filter.");
            Save(lateAt,500000,500000);
            await writer.FlushAsync();
            var earlier=items.Where(r=>r.Id<=initialFence).ToArray();
            foreach (var period in Enum.GetValues<StatisticsPeriod>())
            {
                browser.LoadMoneyTrend(period);await browser.PendingOperation;
                var seen=new HashSet<long>();var pages=0;
                while(true)
                {
                    if (++pages>3)throw new InvalidOperationException("Unbounded trend fixture.");
                    var state=browser.State;var chart=state.MoneyTrend!;
                    check(chart.Matches(money)&&chart.Fence==initialFence&&chart.Period==period,
                        "Loading a chart picked up a later commit.");
                    windows++;
                    var display=chart.Points.Where(p=>p.HasUnresolvedGil()).ToArray();
                    check(chart.Points.Where(p=>!p.HasUnresolvedGil()).All(p=>chart.UnresolvedHistory(p) is null)&&
                        chart.Points.All(p=>p.FromUtc>=chart.WindowFromUtc&&p.ToUtc<=chart.WindowToUtc),
                        "Missing or classified-only intervals have a route, or escape the chart window.");
                    if(period==StatisticsPeriod.Day)
                    {
                        var missing=chart.Points.First(p=>!p.HasEvidence);
                        var absent=money.UnresolvedHistory() with{Range=new(missing.FromUtc,missing.ToUtc)};
                        check(!chart.OffersHistory(absent)&&!browser.TryOpenRelatedHistory(browser.State,absent,HistoryOrigin.Dashboard),
                            "Empty day accepted an unresolved history.");
                        rejected++;
                        if(pages==1)
                        {
                            var designated=chart.Points.Single(p=>p.FromUtc<=start.AddDays(100)&&p.ToUtc>start.AddDays(100));
                            check(designated.HasEvidence&&!designated.HasUnresolvedGil()&&chart.UnresolvedHistory(designated) is null&&
                                chart.OffersHistory(chart.History(designated)), "Classified-only activity lost its ordinary path or acquired an unresolved one.");
                            check(chart.WindowFromUtc==split,"Unexpected daily page boundary.");
                        }
                    }
                    foreach (var p in display)
                    {
                        var link=chart.UnresolvedHistory(p)!;
                        var chosen=earlier.Where(r=>r.At>=p.FromUtc&&r.At<p.ToUtc).OrderByDescending(r=>r.At).ThenByDescending(r=>r.Id).ToArray();
                        var ids=chosen.Select(r=>r.Id).ToArray();
                        check(chosen.Length>0&&ids.All(seen.Add)&&chosen.Sum(r=>r.Up)==p.UnresolvedIn&&chosen.Sum(r=>r.Down)==p.UnresolvedOut&&
                            chart.OffersHistory(link)&&link==money.UnresolvedHistory() with{Range=new(p.FromUtc,p.ToUtc)},
                            "Interval amount or wallet selection changed.");
                        foreach (var invalid in new[]{link with{Range=new(p.FromUtc.AddTicks(1),p.ToUtc)},link with{ExactAsset=null},
                            link with{ItemId=2,ExactAsset=new AssetKey(AssetNamespace.Item,2)},link with{Domain=other.ToString()},
                            link with{Cause=FlowCause.NpcSale},link with{Confidence=Confidence.Unclassified},link with{GapsOnly=true}})
                        {
                            check(!chart.OffersHistory(invalid)&&!browser.TryOpenRelatedHistory(browser.State,invalid,HistoryOrigin.Dashboard),
                                "Rejected bucket configuration opened a broader history.");
                            rejected++;
                        }
                        var source=browser.State;
                        check(!browser.TryOpenRelatedHistory(source with{},link,HistoryOrigin.Dashboard)&&
                            browser.TryOpenRelatedHistory(source,link,HistoryOrigin.Dashboard),"Stale or displayed interval request mishandled.");
                        await browser.PendingOperation;
                        var details=browser.State;
                        check(details.Filter==link&&details.Dashboard?.Fence==initialFence&&details.HistoryReturn?.Origin==HistoryOrigin.Dashboard&&
                            ReferenceEquals(details.HistoryReturn.MoneyTrend,chart)&&details.Rows.Select(r=>r.Commit).SequenceEqual(ids)&&
                            details.Activities.Select(a=>a.RootCommit).SequenceEqual(ids)&&details.Rows.All(r=>r.UnresolvedAmount is not null)&&
                            details.Activities.Sum(a=>a.UnresolvedAmount!.Value.Decrease)==p.UnresolvedOut&&
                            details.Rows.Sum(r=>r.UnresolvedAmount!.Value.Increase)==p.UnresolvedIn,
                            "Timeline and groups do not retain the chart window, wallet amounts or ordering.");
                        check(browser.TryLoadUnresolvedReview(details),"Review disabled after entering the trend interval.");
                        await browser.PendingOperation;
                        var ranked=browser.State.UnresolvedReview!;
                        check(ranked.Total==new UnresolvedGil(p.UnresolvedIn,p.UnresolvedOut)&&ranked.Records==ids.Length&&ranked.Fence==initialFence,
                            "Largest movements did not agree with chart totals.");
                        var first=ranked.LargestIncreases.FirstOrDefault()??ranked.LargestDecreases.First();
                        check(ids.Contains(first.Commit)&&browser.TryOpenUnresolvedOriginal(browser.State,first),"Ranked original was not selectable.");
                        await browser.PendingOperation;
                        check(browser.State.UnresolvedOriginal?.Detail?.Item.Commit==first.Commit&&browser.TryReturnFromHistory(browser.State),
                            "Original was lost or return disabled.");
                        await browser.PendingOperation;
                        check(browser.State.HistoryReturn is null&&browser.State.Filter==originalFilter&&ReferenceEquals(browser.State.MoneyTrend,chart)&&
                            ReferenceEquals(browser.State.Dashboard,original.Dashboard)&&ReferenceEquals(browser.State.MoneyFlow,money)&&
                            browser.State.UnresolvedReview is null&&browser.State.UnresolvedOriginal is null,
                            "Chart window, prior item filter or frozen wallet lost on return.");
                        visits++;
                        routes.Add(new{Period=period.ToString(),Window=pages,p.FromUtc,p.ToUtc,p.UnresolvedIn,p.UnresolvedOut,Originals=ids});
                    }
                    if(chart.OlderWindowToUtc is null)break;
                    var oldSelection=chart.UnresolvedHistory(display[^1])!;
                    check(browser.TryNextMoneyTrend(browser.State),"Earlier interval window rejected.");
                    await browser.PendingOperation;
                    check(!browser.TryOpenRelatedHistory(browser.State,oldSelection,HistoryOrigin.Dashboard),"Off-screen interval remained selectable.");
                    rejected++;
                }
                check(seen.SetEquals(earlier.Select(i=>i.Id)),"Calendar windows skipped or duplicated unresolved originals.");
            }
            browser.Refresh(originalFilter,false);await browser.PendingOperation;
            browser.LoadMoneyTrend(StatisticsPeriod.Day);await browser.PendingOperation;
            var updated=browser.State.MoneyTrend!;
            check(updated.Fence==next&&updated.Points[^1].UnresolvedIn==502300&&updated.Points[^1].UnresolvedOut==501804,
                "Refresh failed to include a later record sharing the last tick.");
            var result=new{Synthetic=true,OriginalFence=initialFence,Refreshed=next,Windows=windows,Visits=visits,Rejected=rejected,Routes=routes};
            await File.WriteAllTextAsync(Path.Combine(folder,"routes.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine($"Unresolved trend visits {visits}, windows {windows}, rejected {rejected}.");
        }
        finally { await browser.StopAsync(); }
    }
}
