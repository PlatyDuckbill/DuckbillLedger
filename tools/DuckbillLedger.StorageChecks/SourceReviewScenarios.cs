using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class SourceReviewScenarios
{
    private const FlowCause Cause=FlowCause.NpcSale;
    private sealed record Payment(long Commit,DateTimeOffset At,MoneySourceRow Amount,bool Quantity,bool Gap);

    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"source-review");
        var path=Path.Combine(folder,"ledger.db");
        var character=new CharacterKey(GameRegion.Korea,9986);
        var session=new LedgerSession(Guid.NewGuid(),character);
        var wallet=new LedgerDomain("character",character.ContentId,2000);
        var bag=new LedgerDomain("character",character.ContentId,0);
        var gil=new AssetKey(AssetNamespace.Item,1);
        var start=new DateTimeOffset(2026,1,2,0,0,0,TimeSpan.Zero);
        var range=new HistoryRange(start,start.AddDays(2));
        var physical=new List<Payment>();
        var reader=new LedgerReader(path,character,LedgerPurpose.Offline);
        var browser=new LedgerBrowser();
        long next=0;
        await using var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline);
        void Save(DateTimeOffset at,long ci,long ce,long ei,long ee,bool quantity=false,bool gap=false)
        {
            FlowLeg Row(long n,bool outflow=false,bool estimate=false)=>new(wallet,gil,"Gil",true,
                outflow?FlowKind.Expenditure:FlowKind.Acquisition,n,estimate?Confidence.Estimated:Confidence.Confirmed,
                true,"synthetic classified original",IsOutflow:outflow,Cause:Cause);
            var flows=new List<FlowLeg>{
                Row(700001) with{Cause=FlowCause.RouletteBonus},Row(700002,true) with{IsCurrency=false},
                Row(700003) with{Asset=new(AssetNamespace.EventItem,1)},Row(700004,true) with{Domain=bag},
                Row(700005) with{Kind=FlowKind.Transfer},Row(700006,true) with{Kind=FlowKind.Conversion},
                Row(700007) with{QuantityVerified=false},Row(700008,true) with{Confidence=Confidence.Unclassified},
                Row(700009) with{Kind=FlowKind.Unknown}};
            if(ci>0){if(ci>1){flows.Add(Row(1));flows.Add(Row(ci-1));}else flows.Add(Row(ci));}
            if(ce>0)flows.Add(Row(ce,true));
            if(ei>0)flows.Add(Row(ei,false,true));
            if(ee>0)flows.Add(Row(ee,true,true));
            var updates=new List<DomainUpdate>();
            if(quantity)updates.Add(new(wallet,1,false,true,[new(gil,"Gil",true,0,0)]));
            if(gap)updates.Add(new(bag,1,true,false,[]));
            var id=++next;
            if(writer.TryEnqueue(new(character,new(session.Id,"payments",id),at,id,"offline","synthetic source review",
                [..updates],[..flows]))!=AdmissionResult.Accepted)throw new InvalidOperationException("Payment fixture rejected.");
            if(at>=range.FromUtc&&at<range.ToUtc&&ci+ce+ei+ee>0)
                physical.Add(new(id,at,new(Cause,ci,ce,ei,ee),quantity,gap));
        }

        static Payment[] Eligible(IEnumerable<Payment> records,bool estimates)=>records.Select(r=>estimates?r:
                r with{Amount=r.Amount with{EstimatedIncome=0,EstimatedExpense=0}})
            .Where(r=>r.Amount.Income(true)>0||r.Amount.Expense(true)>0).ToArray();
        void Verify(SourceGilReview page,IEnumerable<Payment> expected,string title)
        {
            var rows=expected.ToArray();
            var total=new MoneySourceRow(Cause,rows.Sum(r=>r.Amount.ConfirmedIncome),rows.Sum(r=>r.Amount.ConfirmedExpense),
                rows.Sum(r=>r.Amount.EstimatedIncome),rows.Sum(r=>r.Amount.EstimatedExpense));
            check(page.Records==rows.Length&&page.Total==total&&page.Increases==rows.Count(r=>r.Amount.Income(true)>0)&&
                page.Decreases==rows.Count(r=>r.Amount.Expense(true)>0),title+" incorrect totals, confidence or counts");
            foreach(var down in new[]{true,false})
            {
                long Amount(Payment item)=>down?item.Amount.Expense(true):item.Amount.Income(true);
                var ordered=rows.Where(r=>Amount(r)>0).OrderByDescending(Amount).ThenByDescending(r=>r.At).ThenByDescending(r=>r.Commit)
                    .Take(10).Select(r=>new SourceGilRecord(r.Commit,r.At,r.Amount));
                check((down?page.LargestDecreases:page.LargestIncreases).SequenceEqual(ordered),title+" sorting, bounds or opposite amount lost");
            }
        }
        try
        {
            if(writer.TryEnqueue(new(character,new(session.Id,"payments",++next),start.AddHours(-1),next,"offline","opening",
                [new(wallet,1,true,true,[new(gil,"Gil",true,null,0)])],[]))!=AdmissionResult.Accepted)
                throw new InvalidOperationException("Payment baseline rejected.");
            Save(start.AddTicks(-1),800000,900000,0,0);
            Save(start,2500,31000,11000,2000,true,true);
            Save(start.AddMinutes(10),12000,0,0,0);
            Save(start.AddMinutes(15),0,0,2000,45000);
            for(var i=0;i<405;i++)
                Save(start.AddHours(i%3+1),i%2==0?250:i%51,i%5==0?200:i%27,
                    i%4==0?30:0,i%7==0?10:0,i%8==0,i%16==0);
            Save(start.AddDays(1),0,0,0,0);
            Save(range.ToUtc,700000,700000,0,0);
            await writer.FlushAsync();
            var money=await reader.MoneyFlowAsync(range);
            var stored=physical.ToArray();
            var source=money.Sources.Single(r=>r.Cause==Cause);
            Task<SourceGilReview> Read(HistoryFilter filter)=>reader.SourceGilAsync(filter,money.Fence,money.Dataset,money.Revision);
            var reports=new List<SourceGilReview>();
            foreach(var estimates in new[]{false,true})
            {
                var filter=money.History(Cause,estimates);
                var review=await Read(filter);
                reports.Add(review);
                var matches=Eligible(stored,estimates);
                Verify(review,matches,"full");
                check(review.Total==(estimates?source:source with{EstimatedIncome=0,EstimatedExpense=0})&&
                    review.LargestIncreases[0].Commit==(estimates?3:4)&&review.LargestDecreases[0].Commit==(estimates?5:3),
                    "Largest payments beyond page one did not follow estimated toggle.");
                var narrow=filter with{Range=new(start.AddHours(1),start.AddHours(2))};
                Verify(await Read(narrow),matches.Where(p=>p.At>=narrow.Range.FromUtc&&p.At<narrow.Range.ToUtc),"hour");
                Verify(await Read(filter with{Range=new(start,start.AddTicks(1))}),matches.Where(r=>r.At==start),"first instant");
                Verify(await Read(filter with{Range=new(start.AddDays(1),range.ToUtc)}),[],"no direct amount");
                Verify(await Read(filter with{GapsOnly=true}),matches.Where(r=>r.Gap),"gap");
                Verify(await Read(filter with{QuantityRecordsOnly=true}),matches.Where(r=>r.Quantity),"quantity");
                Verify(await Read(filter with{StatisticsFlow=new(true,Cause),QuantityRecordsOnly=true,GapsOnly=true}),
                    matches.Where(r=>r.Gap&&r.Quantity),"statistics and gap");
                Verify(await Read(filter with{Confidence=Confidence.Confirmed}),[],"original confidence");
                var first=await reader.HistoryAsync(filter);
                check(first.Items.Length==200&&first.Items.All(i=>i.Commit>5),"Largest fixture unexpectedly fit in first page.");
                var dictionary=matches.ToDictionary(m=>m.Commit);
                var seen=new HashSet<long>();
                HistoryCursor? cursor=null;
                do
                {
                    var page=await reader.HistoryAsync(filter,41,cursor,money.Fence);
                    var groups=await reader.ActivitiesAsync(filter,41,cursor,money.Fence);
                    check(page.Items.Length>0&&page.Next==groups.Next&&page.Items.Select(i=>i.Commit).SequenceEqual(groups.Items.Select(r=>r.RootCommit))&&
                        page.Items.Select(i=>i.SelectedMoney).SequenceEqual(groups.Items.Select(i=>i.SelectedMoney))&&
                        page.Items.All(r=>seen.Add(r.Commit)&&dictionary.TryGetValue(r.Commit,out var item)&&item.Amount==r.SelectedMoney),
                        "Grouped, direct and ranked contributions differed.");
                    cursor=page.Next;
                }while(cursor is not null);
                check(seen.SetEquals(dictionary.Keys),"Missing source originals across pages.");
            }

            browser.Open(path,character,LedgerPurpose.Offline);await browser.PendingOperation;
            browser.Refresh(new(range),false);await browser.PendingOperation;
            check(!browser.TryLoadGilReview(browser.State),"Unscoped history opened a source review.");
            var choice=money.History(Cause);
            check(browser.TryOpenRelatedHistory(browser.State,choice,HistoryOrigin.Dashboard),"Source drill-down rejected.");
            await browser.PendingOperation;
            check(browser.TryOpenOriginal(browser.State.Dashboard!,4),"Independent original lookup unavailable.");
            await browser.PendingOperation;
            var saved=browser.State;
            Save(start.AddHours(4),550000,440000,330000,220000);await writer.FlushAsync();
            check(!browser.TryLoadUnresolvedReview(saved)&&!browser.TryLoadGilReview(saved with{})&&browser.TryLoadGilReview(saved),
                "Unresolved-only entry accepted a classified source or snapshot admission changed.");
            await browser.PendingOperation;
            var ready=browser.State;
            check(ready.Error is null&&ReferenceEquals(ready.GilReview,ready.SourceReview)&&ready.UnresolvedReview is null&&ready.InspectingMoney&&
                ready.SourceReview!.Matches(saved.Dashboard!,choice)&&!ready.SourceReview.Matches(saved.Dashboard! with{Fence=next},choice)&&
                !ready.SourceReview.Matches(saved.Dashboard!,money.History(Cause,false))&&!browser.TryLoadGilReview(ready),
                "Source review did not preserve the expected inspection.");
            Verify(ready.SourceReview!,stored,"pinned");
            var pick=ready.SourceReview!.LargestIncreases[0];
            check(!browser.TryOpenGilOriginal(ready,pick with{})&&!browser.TryOpenGilOriginal(saved,pick)&&
                !browser.TryOpenGilOriginal(ready,new UnresolvedGilRecord(pick.Commit,pick.ObservedAt,new(1,1)))&&
                browser.TryOpenGilOriginal(ready,pick),"A copied or wrong-type original displaced the visible record.");
            await browser.PendingOperation;
            var selected=browser.State;
            check(selected.ReviewOriginal?.Detail?.Item.Commit==3&&selected.ReviewOriginal.Fence==money.Fence&&
                selected.ReviewOriginal.Detail.Original!.Flows.Length>10&&selected.UnresolvedOriginal is null&&
                selected.OriginalLookup?.Commit==4&&selected.Rows==saved.Rows&&selected.Activities==saved.Activities,
                "Review truncated simultaneous evidence or replaced an existing lookup.");
            check(!browser.TryCloseUnresolvedReview(selected)&&!browser.TryCloseGilOriginal(ready)&&browser.TryCloseGilOriginal(selected)&&
                !browser.TryCloseGilOriginal(browser.State),"Stale or wrong-scope closure affected active source review.");
            check(browser.TryOpenGilOriginal(browser.State,ready.SourceReview.LargestDecreases[0]),"Expense original rejected.");
            await browser.PendingOperation;
            check(browser.State.ReviewOriginal?.Commit==5&&!browser.TryCloseGilReview(ready)&&browser.TryCloseGilReview(browser.State)&&
                browser.State.GilReview is null&&browser.State.ReviewOriginal is null&&browser.State.OriginalLookup?.Commit==4,
                "Closing a source payment discarded the separate original.");
            check(browser.TryLoadGilReview(browser.State),"Reopen source review failed.");await browser.PendingOperation;
            check(browser.TryReturnFromHistory(browser.State),"Failed to return to dashboard.");await browser.PendingOperation;
            check(browser.State.MoneyFlow?.Fence==money.Fence&&browser.State.GilReview is null&&browser.State.ReviewOriginal is null&&
                browser.State.HistoryReturn is null,"Return discarded the old dashboard or kept a stale ranking.");
            browser.Refresh(choice,false);await browser.PendingOperation;
            check(browser.TryLoadGilReview(browser.State),"Refreshed source ranking unavailable.");await browser.PendingOperation;
            var latest=browser.State.SourceReview!;
            Verify(latest,physical,"after refresh");
            check(latest.Fence==next&&latest.LargestIncreases[0].Commit==next&&latest.LargestDecreases[0].Commit==next&&
                !browser.TryOpenGilOriginal(browser.State,pick),"New ranking admitted an old original or ignored the new largest payment.");
            browser.ResetFilters();await browser.PendingOperation;
            check(browser.State.GilReview is null&&browser.State.ReviewOriginal is null&&!browser.State.InspectingMoney,
                "Source review survived a filter reset.");
            async Task Deny<T>(Func<Task> work) where T:Exception
            {
                try{await work();}catch(T){check(true,"Rejected");return;}
                check(false,"Expected "+typeof(T).Name);
            }
            foreach(var invalid in new[]{money.History(),money.UnresolvedHistory(),choice with{Cause=null},
                choice with{ItemId=4},choice with{ExactAsset=null},choice with{StatisticsFlow=new(false,Cause)},
                choice with{StatisticsFlow=new(true,FlowCause.NpcPurchase)},choice with{Domain=bag.ToString()}})
                await Deny<ArgumentException>(()=>Read(invalid));
            await Deny<ArgumentException>(()=>reader.SourceGilAsync(choice,next+1,money.Dataset,money.Revision));
            await Deny<InvalidOperationException>(()=>reader.SourceGilAsync(choice,next,Guid.NewGuid(),money.Revision));
            await Deny<InvalidOperationException>(()=>reader.SourceGilAsync(choice,next,money.Dataset,Guid.NewGuid()));
            await Deny<OperationCanceledException>(()=>reader.SourceGilAsync(choice,next,money.Dataset,money.Revision,new(true)));
            var result=new{Synthetic=true,OriginalFence=money.Fence,LatestFence=latest.Fence,Before=reports[1],ConfirmedOnly=reports[0],
                NewLargest=latest.LargestIncreases[0],Simultaneous=true,PreservedNumberSearch=true};
            await File.WriteAllTextAsync(Path.Combine(folder,"summary.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine($"Source review {reports[1].Records} originals; largest +{reports[1].LargestIncreases[0].Amount.Income(true)} -{reports[1].LargestDecreases[0].Amount.Expense(true)}");
        }
        finally{await browser.StopAsync();}
    }
}
