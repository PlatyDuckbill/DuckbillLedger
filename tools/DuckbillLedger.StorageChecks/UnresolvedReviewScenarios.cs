using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class UnresolvedReviewScenarios
{
    private sealed record Expected(long Id,DateTimeOffset At,long Plus,long Minus,long Tagged,bool Gap,bool HasQuantity);

    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"unresolved-review");
        var path=Path.Combine(folder,"ledger.db");
        var character=new CharacterKey(GameRegion.Korea,9983);
        var wallet=new LedgerDomain("character",character.ContentId,2000);
        var bag=new LedgerDomain("character",character.ContentId,0);
        var gil=new AssetKey(AssetNamespace.Item,1);
        var start=new DateTimeOffset(2026,4,1,0,0,0,TimeSpan.Zero);
        var range=new HistoryRange(start,start.AddDays(2));
        var session=new LedgerSession(Guid.NewGuid(),character);
        var reader=new LedgerReader(path,character,LedgerPurpose.Offline);
        var browser=new LedgerBrowser();
        var expected=new List<Expected>();
        await using var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        long serial=0;
        FlowLeg In(long n)=>new(wallet,gil,"gil",true,FlowKind.Unknown,n,Confidence.Unclassified,true,"offline");
        FlowLeg Out(long n)=>In(n) with{IsOutflow=true};
        void Save(DateTimeOffset at,long increase,long decrease,long tagged=0,bool gap=false,bool quantity=false)
        {
            var updates=new List<DomainUpdate>();var flows=new List<FlowLeg>();
            var id=++serial;
            // Deliberately include irrelevant movements larger than the unknown amount.
            flows.AddRange([In(900000) with{Domain=bag},In(900001) with{QuantityVerified=false},
                Out(900002) with{IsCurrency=false},Out(900003) with{Asset=new(AssetNamespace.EventItem,1)},
                In(900004) with{Kind=FlowKind.Acquisition,Confidence=Confidence.Estimated,Cause=FlowCause.GilObtained},
                Out(900005) with{Confidence=Confidence.Confirmed,Kind=FlowKind.Expenditure,Cause=FlowCause.NpcPurchase}]);
            if(increase>0)flows.Add(In(increase));
            if(decrease>0)flows.Add(Out(decrease));
            if(tagged>0)flows.Add(In(tagged) with{Kind=FlowKind.Acquisition,Cause=FlowCause.GilObtained});
            if(quantity)
                updates.Add(new(wallet,1,false,true,[new(gil,"gil",true,0,0)]));
            if(gap)updates.Add(new(bag,1,true,false,[]));
            if(gap&&!quantity)throw new InvalidOperationException("Gap observations must apply the wallet.");
            if(writer.TryEnqueue(new(character,new(session.Id,"unresolved-table",id),at,id,"offline","synthetic ranking",
                [..updates],[..flows]))!=AdmissionResult.Accepted)throw new InvalidOperationException("Rejected ranked amount fixture.");
            if(at>=range.FromUtc&&at<range.ToUtc&&(increase>0||decrease>0||tagged>0))
                expected.Add(new(id,at,increase+tagged,decrease,tagged,gap,quantity));
        }
        void Verify(UnresolvedGilReview review,IEnumerable<Expected> selections,string description)
        {
            var items=selections.ToArray();
            check(review.Records==items.Length&&review.Increases==items.Count(x=>x.Plus>0)&&review.Decreases==items.Count(x=>x.Minus>0)&&
                review.Total==new UnresolvedGil(items.Sum(x=>x.Plus),items.Sum(x=>x.Minus)),description+" · count or total mismatch");
            foreach(var outgoing in new[]{false,true})
            {
                long Value(Expected item)=>outgoing?item.Minus:item.Plus;
                var ranked=items.Where(i=>Value(i)>0).OrderByDescending(Value).ThenByDescending(i=>i.At).ThenByDescending(i=>i.Id).Take(10)
                    .Select(x=>new UnresolvedGilRecord(x.Id,x.At,new(x.Plus,x.Minus)));
                check((outgoing?review.LargestDecreases:review.LargestIncreases).SequenceEqual(ranked),description+" · ranking mismatch");
            }
        }
        try
        {
            if(writer.TryEnqueue(new(character,new(session.Id,"unresolved-table",++serial),start.AddHours(-2),serial,"offline","start",
                [new(wallet,1,true,true,[new(gil,"gil",true,null,0)])],[]))!=AdmissionResult.Accepted)throw new InvalidOperationException();
            Save(start.AddTicks(-1),600000,0);
            Save(start,12000,12000,500,true,true);
            Save(start.AddSeconds(2),0,42000);
            for(var i=0;i<245;i++)
            {
                var large=i<15;
                Save(start.AddHours(1+i%4),large?250:i%5,large?350:i%13,i%3==0?7:0,i%14==0,i%7==0);
            }
            Save(start.AddDays(1),0,0);
            Save(range.ToUtc,90000,90000);
            await writer.FlushAsync();
            var snapshot=await reader.MoneyFlowAsync(range);
            var filter=snapshot.UnresolvedHistory();
            Task<UnresolvedGilReview> Read(HistoryFilter selection)=>
                reader.UnresolvedGilAsync(selection,snapshot.Fence,snapshot.Dataset,snapshot.Revision);
            var review=await Read(filter);
            Verify(review,expected,"raw selection");
            check(review.Total==new UnresolvedGil(snapshot.UnresolvedIn,snapshot.UnresolvedOut)&&review.Increases+review.Decreases>review.Records,
                "Dashboard, opposite signs or number of original records drifted.");
            check(review.LargestIncreases[0] is {Commit:3,Amount.Increase:12500,Amount.Decrease:12000} &&
                review.LargestDecreases[0] is {Commit:4,Amount.Decrease:42000},"Large movement beyond first page missing.");
            var narrow=new HistoryRange(start.AddHours(2),start.AddHours(4));
            Verify(await Read(filter with{Range=narrow}),expected.Where(i=>i.At>=narrow.FromUtc&&i.At<narrow.ToUtc),"narrow window");
            Verify(await Read(filter with{GapsOnly=true}),expected.Where(i=>i.Gap),"gap predicate");
            Verify(await Read(filter with{QuantityRecordsOnly=true}),expected.Where(i=>i.HasQuantity),"quantity only");
            Verify(await Read(filter with{Confidence=Confidence.Confirmed}),[],"confirmed only");
            Verify(await Read(filter with{Range=new(start.AddDays(1),range.ToUtc)}),[],"no unclassified movements");
            var bySource=filter with{StatisticsFlow=new(true,FlowCause.GilObtained)};
            var subset=expected.Where(i=>i.Tagged>0).Select(i=>i with{Plus=i.Tagged,Minus=0}).ToArray();
            Verify(await Read(bySource),subset,"recorded statistics key");
            Verify(await Read(filter with{ExactAsset=null}),expected,"legacy wallet selection");
            Verify(await Read(bySource with{QuantityRecordsOnly=true}),subset.Where(i=>i.HasQuantity),"statistics and quantities");
            Verify(await Read(bySource with{GapsOnly=true,QuantityRecordsOnly=true}),subset.Where(i=>i.Gap&&i.HasQuantity),"mixed restrictions");
            Verify(await Read(filter with{Range=new(start,start.AddTicks(1))}),expected.Where(i=>i.At==start),"single tick");
            foreach(var selection in new[]{filter,bySource})
            {
                var chosen=(selection==filter?expected.ToArray():subset).ToDictionary(i=>i.Id);
                var unclassified=new HashSet<long>();
                HistoryCursor? cursor=null;
                do
                {
                    var raw=await reader.HistoryAsync(selection,31,cursor,snapshot.Fence);
                    var grouped=await reader.ActivitiesAsync(selection,31,cursor,snapshot.Fence);
                    check(raw.Items.Length>0 && raw.Items.Select(r=>r.Commit).SequenceEqual(grouped.Items.Select(r=>r.RootCommit))&&
                        raw.Next==grouped.Next,"Raw vs grouped selection changed.");
                    check(raw.Items.All(row=>unclassified.Add(row.Commit)&&chosen.TryGetValue(row.Commit,out var match)&&
                        row.UnresolvedAmount==new UnresolvedGil(match.Plus,match.Minus))&&
                        raw.Items.Select(r=>r.UnresolvedAmount).SequenceEqual(grouped.Items.Select(r=>r.UnresolvedAmount))&&
                        grouped.Items.All(r=>r.SelectedMoney is null),"Wrong wallet contribution on visible row.");
                    cursor=raw.Next;
                }while(cursor is not null && unclassified.Count<=chosen.Count);
                check(unclassified.SetEquals(chosen.Keys),"Missing page of unresolved contributions.");
            }
            check((await reader.HistoryAsync(snapshot.History())).Items.All(r=>r.UnresolvedAmount is null)&&
                (await reader.ActivitiesAsync(snapshot.History())).Items.All(r=>r.UnresolvedAmount is null),
                "General history acquired an unresolved-only display amount.");
            browser.Open(path,character,LedgerPurpose.Offline);await browser.PendingOperation;
            browser.Refresh(new(range),false);await browser.PendingOperation;
            check(!browser.TryLoadUnresolvedReview(browser.State),"Ranking started outside unresolved history.");
            check(browser.TryOpenRelatedHistory(browser.State,filter,HistoryOrigin.Dashboard),"Could not open unresolved history.");
            await browser.PendingOperation;
            check(browser.State.Rows.Length==200 && browser.State.Rows.All(r=>r.Commit!=3&&r.Commit!=4),"First page unexpectedly contains older top movements.");
            check(browser.TryOpenOriginal(browser.State.Dashboard!,5),"Independent lookup was not prepared.");
            await browser.PendingOperation;
            var initial=browser.State;
            Save(start.AddHours(5),400000,800000);
            await writer.FlushAsync();
            check(!browser.TryLoadUnresolvedReview(initial with{}) && browser.TryLoadUnresolvedReview(initial),"Ranking accepted stale state or refused visible state.");
            await browser.PendingOperation;
            var reviewed=browser.State;
            check(reviewed.Error is null&&reviewed.InspectingMoney&&reviewed.UnresolvedReview is not null&&
                reviewed.UnresolvedReview.Matches(initial.Dashboard!,filter)&&
                !reviewed.UnresolvedReview.Matches(initial.Dashboard! with{Revision=Guid.NewGuid()},filter)&&
                !reviewed.UnresolvedReview.Matches(initial.Dashboard!,filter with{GapsOnly=true})&&
                !browser.TryLoadUnresolvedReview(reviewed),"Ranking snapshot, admission or session protection failed.");
            Verify(reviewed.UnresolvedReview!,expected.Where(e=>e.Id<=snapshot.Fence),"late write");
            var first=reviewed.UnresolvedReview!.LargestIncreases[0];
            check(!browser.TryOpenUnresolvedOriginal(reviewed,first with{})&&!browser.TryOpenUnresolvedOriginal(initial,first)&&
                browser.TryOpenUnresolvedOriginal(reviewed,first),"Stale, fabricated or current ranked entry admission failed.");
            await browser.PendingOperation;
            check(browser.State.UnresolvedOriginal?.Detail?.Item.Commit==3&&browser.State.UnresolvedOriginal.Fence==snapshot.Fence&&
                browser.State.OriginalLookup?.Commit==5&&browser.State.Rows==initial.Rows&&browser.State.Activities==initial.Activities,
                "Direct unresolved lookup changed the independent lookup, list or cutoff.");
            check(!browser.TryCloseUnresolvedOriginal(reviewed)&&browser.TryCloseUnresolvedOriginal(browser.State)&&
                browser.State.UnresolvedOriginal is null && !browser.TryCloseUnresolvedOriginal(browser.State),"Stale original close affected another row.");
            check(browser.TryOpenUnresolvedOriginal(browser.State,reviewed.UnresolvedReview.LargestDecreases[0]),"Decreasing leg lookup failed.");
            await browser.PendingOperation;
            check(browser.State.UnresolvedOriginal?.Detail?.Item.Commit==4&&!browser.TryCloseUnresolvedReview(reviewed)&&
                browser.TryCloseUnresolvedReview(browser.State)&&browser.State.UnresolvedReview is null&&browser.State.UnresolvedOriginal is null&&
                browser.State.OriginalLookup?.Commit==5&&browser.State.Filter==initial.Filter,"Closing ranking changed original lookup or left a stale preview.");
            check(browser.TryLoadUnresolvedReview(browser.State),"Could not reopen ranking.");await browser.PendingOperation;
            check(browser.TryReturnFromHistory(browser.State),"Dashboard return unavailable.");await browser.PendingOperation;
            check(browser.State.UnresolvedReview is null&&browser.State.UnresolvedOriginal is null&&!browser.State.Filter.UnresolvedMoneyOnly&&
                browser.State.MoneyFlow?.Fence==snapshot.Fence,"Return lost old dashboard or kept a ranking.");
            browser.Refresh(filter,false);await browser.PendingOperation;
            check(browser.TryLoadUnresolvedReview(browser.State),"New unresolved ranking unavailable.");await browser.PendingOperation;
            Verify(browser.State.UnresolvedReview!,expected,"refreshed");
            check(!browser.TryOpenUnresolvedOriginal(browser.State,first)&&browser.State.UnresolvedReview!.LargestDecreases[0].Commit==serial,
                "Replaced ranking admitted stale row or missed the new largest amount.");
            browser.ResetFilters();await browser.PendingOperation;
            check(browser.State.UnresolvedReview is null&&browser.State.UnresolvedOriginal is null&&!browser.State.InspectingMoney,"Hidden ranking survived clearing filters.");

            async Task Reject<T>(Func<Task> action) where T:Exception
            {
                try {await action();}
                catch(T){check(true,"Rejected");return;}
                check(false,"Unexpectedly accepted "+typeof(T).Name);
            }
            await Reject<ArgumentException>(()=>Read(snapshot.History()));
            await Reject<ArgumentException>(()=>Read(filter with{Domain=bag.ToString()}));
            await Reject<ArgumentException>(()=>reader.UnresolvedGilAsync(filter,serial+1,snapshot.Dataset,snapshot.Revision));
            await Reject<InvalidOperationException>(()=>reader.UnresolvedGilAsync(filter,serial,Guid.NewGuid(),snapshot.Revision));
            await Reject<InvalidOperationException>(()=>reader.UnresolvedGilAsync(filter,serial,snapshot.Dataset,Guid.NewGuid()));
            await Reject<OperationCanceledException>(()=>reader.UnresolvedGilAsync(filter,serial,snapshot.Dataset,snapshot.Revision,new(true)));
            var result=new{Synthetic=true,review.Records,review.Increases,review.Decreases,review.Total,review.Fence,
                FirstIn=review.LargestIncreases[0],FirstOut=review.LargestDecreases[0],AllPages=true,Latest=serial};
            await File.WriteAllTextAsync(Path.Combine(folder,"summary.json"),JsonSerializer.Serialize(result));
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        finally{await browser.StopAsync();}
    }
}
