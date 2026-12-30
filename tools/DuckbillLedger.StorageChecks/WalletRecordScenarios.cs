using System.Globalization;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class WalletRecordScenarios
{
    private sealed class Clock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(2026, 3, 4, 16, 0, 0, TimeSpan.Zero);
    }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root,"wallet-records");
        var path = Path.Combine(folder,"ledger.db");
        var character = new CharacterKey(GameRegion.Korea,9982);
        var session = new LedgerSession(Guid.NewGuid(),character);
        var wallet = new LedgerDomain("character",character.ContentId,2000);
        var bag = new LedgerDomain("character",character.ContentId,0);
        var gil = new AssetKey(AssetNamespace.Item,1);
        var time = new Clock();
        var start = new DateTimeOffset(2026,3,3,0,0,0,TimeSpan.Zero);
        var range = new HistoryRange(start,start.AddDays(2));
        var at = start.AddHours(12);
        var unknown = new List<long>();
        long next=0;
        var expected = new Dictionary<int,Dictionary<string,List<long>>>();
        string[] groups=["gap","unapplied","unit","baseline","compared"];
        await using(var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline))
        {
            foreach(var side in new[]{-2,0,1})
            {
                var ids=expected[side]=groups.ToDictionary(g=>g,g=>new List<long>());
                var tick=at.AddDays(side);
                var epoch=100L+side*10;
                void Record(DomainUpdate[] updates,string[] matches,FlowLeg[]? flows=null)
                {
                    var envelope=new CaptureEnvelope(character,new(session.Id,"wallet-records",++next),tick,next,
                        "offline","simultaneous evidence",[..updates],flows is null?[]:[..flows]);
                    if(writer.TryEnqueue(envelope)!=AdmissionResult.Accepted)throw new InvalidOperationException("Fixture rejected.");
                    foreach(var group in matches)ids[group].Add(next);
                    if(matches.Contains("unit"))unknown.Add(next);
                }
                DomainUpdate Value(long? before,long after,bool applied=true,bool currency=true)=>
                    new(wallet,epoch,before is null,applied,[new(gil,"target",currency,before,after)]);
                DomainUpdate Empty(bool ok=true)=>new(bag,epoch,true,ok,[]);
                Record([Value(null,100)],["baseline"]);
                Record([Empty(false),Value(100,100)],["compared"]);
                Record([Value(100,130,false)],["gap","unapplied"]);
                epoch++;
                Record([Empty(),Value(null,100)],["baseline"]);
                Record([Empty(),Value(100,115)],["unit"]);
                Record([Empty(),Value(115,116,false)],["unit","gap"]);
                epoch++;
                Record([Value(null,0)],["baseline"]);
                Record([Value(0,12)],["compared"]);
                Record([Value(12,0)],["compared"]);
                Record([Value(null,200,true,false)],[]);
                Record([Value(200,202,true,false)],[]);
                Record([new(wallet,epoch,true,true,[new(new(AssetNamespace.EventItem,1),"event",true,null,972)])],[]);
                Record([new(bag,epoch,true,false,[new(gil,"bag only",true,null,600)])],[]);
                Record([],[],[new(wallet,gil,"unrelated",true,FlowKind.Acquisition,50,Confidence.Confirmed,true,"synthetic",Cause:FlowCause.GilObtained)]);
                if(side==1)for(var i=0;i<205;i++)Record([Value(null,i)],["baseline"]);
            }
            await writer.FlushAsync();
            check(writer.Status.LastCommit==next && writer.Status.Rejected==0,"Fixture commit or rejection count changed.");
        }
        using(var db=SqliteRuntime.Open(path,false))
        {
            foreach(var id in unknown)
                SqliteRuntime.Execute(db,"UPDATE Observations SET payload=json_remove(payload,'$.Updates[1].Values[0].IsCurrency') WHERE commit_id=$c",("$c",id));
        }

        var reader=new LedgerReader(path,character,LedgerPurpose.Offline);
        var browser=new LedgerBrowser(timeProvider:time);
        var files=0;
        var routes=0;
        var rejects=0;
        static HistoryFilter? Select(WalletRecordLinks links,string key)=>key switch
        {
            "gap"=>links.Gaps, "unapplied"=>links.Unapplied, "unit"=>links.UnknownUnits,
            "baseline"=>links.Baselines, "compared"=>links.Compared, _=>null
        };
        long[] Expected(string group,params int[] days)=>days.SelectMany(day=>expected[day][group]).OrderDescending().ToArray();
        try
        {
            browser.Open(path,character,LedgerPurpose.Offline);await browser.PendingOperation;
            browser.Refresh(new(range),false);await browser.PendingOperation;
            browser.LoadMoneyTrend(StatisticsPeriod.Day);await browser.PendingOperation;
            var view=browser.State;
            var money=view.MoneyFlow!;
            var chart=view.MoneyTrend!;
            var links=money.Records();
            check(view.Error is null && view.ViewError is null && money is {GapRecords:4,UnappliedValues:2,UnprovenQuantityValues:4,
                BaselineValues:211,ObservedNet:0} && money.Income(false)==100 && links.Compared is not null,
                "Missing record types, flow leakage or observed zero hidden.");
            var source=chart.ForSource(FlowCause.GilObtained,true);
            check(!source.Records(source.Points[0]).Any&&!source.OffersHistory(chart.Records(chart.Points[0]).Gaps!),
                "Wallet-wide evidence was offered on a source-specific projection.");
            var nothing=(await reader.MoneyFlowAsync(new(start.AddDays(10),start.AddDays(11)))).Records();
            check(!nothing.Any && groups.All(g=>Select(nothing,g) is null && !nothing.Offers(Select(links,g)!)),
                "Missing observations became known zero or offered empty routes.");

            await using(var late=await LedgerWorkspace.OpenAsync(path,new(Guid.NewGuid(),character),LedgerPurpose.Offline))
            {
                check(late.TryEnqueue(new(character,new(late.Session.Id,"late-baseline",1),at,1,"offline","late",
                    [new(wallet,99,true,true,[new(gil,"later",true,null,2000)])],[]))==AdmissionResult.Accepted,
                    "Failed to append late baseline.");
                await late.FlushAsync();
            }
            check((await reader.MoneyFlowAsync(range)).BaselineValues==212,"Late baseline did not persist.");

            async Task OpenAndReturn(HistoryFilter filter,long[] ids,bool export)
            {
                var before=browser.State;
                check(!browser.TryOpenRelatedHistory(before with{},filter,HistoryOrigin.Dashboard)&&ReferenceEquals(before,browser.State),
                    "Stale evidence request displaced a view.");
                check(browser.TryOpenRelatedHistory(before,filter,HistoryOrigin.Dashboard),"Displayed evidence unavailable "+filter.MoneyScope);
                await browser.PendingOperation;
                var shown=browser.State;
                check(shown.Filter==filter && shown.Dashboard?.Fence==money.Fence && shown.Error is null && shown.ViewError is null &&
                    shown.HistoryReturn?.Origin==HistoryOrigin.Dashboard,"Failed to preserve the history point.");
                check(shown.Rows.Select(i=>i.Commit).SequenceEqual(ids.Take(200)) &&
                    shown.Activities.Select(i=>i.RootCommit).SequenceEqual(ids.Take(200)) && shown.Activities.All(i=>i.SelectedMoney is null),
                    "Raw or grouped records differ from displayed wallet evidence "+filter.MoneyScope);
                if(ids.Length>200)
                {
                    browser.NextPage();await browser.PendingOperation;
                    browser.NextActivities();await browser.PendingOperation;
                    check(browser.State.Rows.Select(r=>r.Commit).SequenceEqual(ids)&&browser.State.Activities.Select(r=>r.RootCommit).SequenceEqual(ids),
                        "Same-time pagination lost evidence or included the late baseline.");
                }
                if(export)
                {
                    foreach(var raw in new[]{true,false})
                    {
                        var file=Path.Combine(folder,$"{++files}.csv");
                        if(raw)browser.Export(file);else browser.ExportActivities(file);
                        await browser.PendingOperation;
                        var data=MoneyHistoryScenarios.Csv(file);
                        check(browser.State.Error is null && data.All(r=>r.Length==(raw?23:24))&&
                            data.Skip(1).Select(row=>long.Parse(row[raw?1:3],CultureInfo.InvariantCulture)).Distinct().SequenceEqual(ids),
                            "CSV rows or columns drifted from selected evidence.");
                    }
                }
                check(browser.TryReturnFromHistory(browser.State),"Return unavailable.");
                await browser.PendingOperation;
                check(ReferenceEquals(browser.State.MoneyFlow,before.MoneyFlow)&&ReferenceEquals(browser.State.Dashboard,before.Dashboard)&&
                    ReferenceEquals(browser.State.MoneyTrend,before.MoneyTrend)&&ReferenceEquals(browser.State.PeriodComparison,before.PeriodComparison)&&
                    browser.State.HistoryReturn is null && browser.State.Filter==before.Filter && browser.State.Error is null,
                    "Return changed comparison, range, graph or source.");
                routes++;
            }
            foreach(var g in groups)
            {
                var filter=Select(links,g)!;
                check(links.Offers(filter)&&filter.ExactAsset==gil&&filter.Domain==wallet.ToString(),"Wrong unit identity.");
                await OpenAndReturn(filter,Expected(g,0,1),true);
                foreach(var p in chart.Points)
                {
                    var slice=Select(chart.Records(p),g)!;
                    var day=(p.FromUtc-start).Days;
                    check(chart.OffersHistory(slice)&&slice.Range.FromUtc==p.FromUtc&&slice.Range.ToUtc==p.ToUtc,
                        "Trend row changed the selected interval.");
                    await OpenAndReturn(slice,Expected(g,day),false);
                }
            }
            var compared=links.Compared!;
            var mixed=compared with{GapsOnly=true};
            check((await reader.HistoryAsync(mixed)).Items.IsEmpty && (await reader.ActivitiesAsync(mixed)).Items.IsEmpty,
                "A failed bag was confused with a wallet gap on a known zero.");
            foreach(var wrong in new[]{mixed,compared with{Cause=FlowCause.GilObtained},compared with{MoneyScope=(MoneyHistoryScope)50},
                compared with{UnresolvedMoneyOnly=true},compared with{Domain=bag.ToString()},compared with{ExactAsset=null},
                compared with{Range=new(start.AddTicks(1),range.ToUtc)},compared with{AssetCurrency=false},compared with{Confidence=Confidence.Confirmed}})
            {
                var before=browser.State;
                check(!browser.TryOpenRelatedHistory(before,wrong,HistoryOrigin.Dashboard)&&ReferenceEquals(before,browser.State),
                    "A fabricated wallet evidence route was accepted.");
                rejects++;
            }
            check(browser.TryLoadMoneyComparison(browser.State),"Period comparison unavailable.");
            await browser.PendingOperation;
            var pair=browser.State.PeriodComparison!;
            foreach(var g in groups)
            {
                await OpenAndReturn(Select(pair.Previous.Records(),g)!,Expected(g,-2),false);
                await OpenAndReturn(Select(pair.Current.Records(),g)!,Expected(g,0,1),false);
            }
            check(!browser.TryOpenRelatedHistory(browser.State,chart.Records(chart.Points[0]).Gaps!,HistoryOrigin.Dashboard),
                "An interval hidden by the comparison was still actionable.");
            check(browser.TryCloseMoneyComparison(browser.State),"Comparison close failed.");
            await browser.PendingOperation;
            var rawUnits=await reader.HistoryAsync(links.UnknownUnits!,fence:money.Fence);
            var quantity=await reader.QuantityStatisticsAsync(links.UnknownUnits!,StatisticsPeriod.Day,TimeZoneInfo.Utc,fence:money.Fence);
            check(quantity.Rows.Sum(r=>r.MissingLabels)==rawUnits.Items.Length&&quantity.Rows.All(r=>r.ObservedNet is null),
                "Missing units became money amounts.");
            var rawGaps=await reader.HistoryAsync(links.Gaps!,fence:money.Fence);
            check(rawGaps.Items.Length==4 && rawGaps.Items.All(i=>i.HasGap),"Gap selector admitted bag-only gaps.");
            var saved=new{Synthetic=true,money.Fence,LinksChecked=routes,CsvFiles=files,Rejected=rejects,
                BaselineRows=links.BaselineValues,ComparedRows=Expected("compared",0,1).Length,money.ObservedNet,KnownZero=links.Compared is not null,
                DisplayedGapRecords=links.GapRecords,MissingUnits=links.UnprovenQuantityValues};
            await File.WriteAllTextAsync(Path.Combine(folder,"routes.json"),JsonSerializer.Serialize(saved));
            Console.WriteLine(JsonSerializer.Serialize(saved));
        }
        finally { await browser.StopAsync(); }
    }
}
