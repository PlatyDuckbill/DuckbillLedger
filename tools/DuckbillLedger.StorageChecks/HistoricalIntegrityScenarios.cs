using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class HistoricalIntegrityScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9861);
    private static readonly LedgerDomain Bag = new("character", Character.ContentId, 0);
    private static readonly AssetKey Item = new(AssetNamespace.Item, 42);
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private const StatisticsPeriod Day = StatisticsPeriod.Day;

    // Only benchmark the isolated stock historical-balances fixture from a completed run.
    public static async Task MeasureAsync(string root, string sample)
    {
        if (!Regex.IsMatch(sample, @"^[0-9]{8}-[0-9]{6}-[a-f0-9]{6}$")) throw new ArgumentException("Expected a generated folder ID.");
        var path = Path.GetFullPath(Path.Combine(root, "..", sample, "historical-balances", "benchmark.db"));
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget is not null || file.Directory!.LinkTarget is not null ||
            file.Directory.Parent!.LinkTarget is not null || file.Directory.Parent.Parent!.FullName != Path.GetFullPath(Path.Combine(root, "..")))
            throw new ArgumentException("Only the offline stock balance benchmark can be measured.");
        using var db = SqliteRuntime.Open(path, true);
        LedgerSchema.Validate(db, Character, LedgerPurpose.Offline);
        if (LedgerWriter.MaximumCommit(db) != 100001 ||
            SqliteRuntime.Long(db,"SELECT count(*) FROM Observations WHERE source='historical-balance-test'") != 100001)
            throw new InvalidDataException("Unexpected balance sample.");
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        using var source = File.OpenRead(path);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(source));
        var results = new List<object>();
        async Task Capture(string name, AssetKey asset, int first, int last, StatisticsPeriod period = Day, long? fence = null)
        {
            var timer = Stopwatch.StartNew();
            var page = await reader.HistoricalBalancesAsync(new(At.AddDays(first), At.AddDays(last)), asset, Bag, period, Utc, fence: fence);
            timer.Stop();
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(page)));
            results.Add(new {Name=name, Ms=timer.Elapsed.TotalMilliseconds, Count=page.Points.Length, Digest=digest});
            Console.WriteLine($"{name}: {timer.Elapsed.TotalMilliseconds:F2} ms, {page.Points.Length} points.");
        }
        await Capture("daily",Item,-1,127);
        await Capture("weekly",Item,-1,127,StatisticsPeriod.Week);
        await Capture("first-window",Item,0,10);
        await Capture("late-window",Item,97,102);
        await Capture("empty-window",Item,-140,-4);
        await Capture("absent",new(AssetNamespace.Item,424242),-1,127);
        await Capture("early-fence",Item,-1,127,fence:50000);
        var output = Path.Combine(root,"balance-reads.json");
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(new {Synthetic=true, Source=sample, Hash=hash, Results=results},
            new JsonSerializerOptions { WriteIndented=true }));
        Console.WriteLine(output);
    }

    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var directory = Path.Combine(root,"balance-integrity");
        var path = Path.Combine(directory,"ledger.db");
        var range = new HistoryRange(At, At.AddDays(6));
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var reader = new LedgerReader(path,Character,LedgerPurpose.Offline);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            void Baseline(int day, params BalanceValue[] values)
            {
                if (writer.TryEnqueue(new(Character,new(session.Id,"balance-identity",day+1),At.AddDays(day),day,
                    "synthetic","historical proof",[new(Bag,day+1,true,true,[..values])],[])) != AdmissionResult.Accepted)
                    throw new InvalidOperationException("Rejected balance fixture.");
            }
            Baseline(0,new BalanceValue(Item,"Item",false,null,8));
            Baseline(1);
            Baseline(2,new BalanceValue(Item,"Currency",true,null,12));
            Baseline(3);
            Baseline(4,new BalanceValue(Item,"Item",false,null,3));
            Baseline(5);
            await writer.FlushAsync();
        }
        var start = await reader.HistoricalBalancesAsync(range, Item, Bag, Day, Utc);
        var future = false;
        try { await reader.HistoricalBalancesAsync(range, Item, Bag, Day, Utc, fence:start.Fence+1); future = true; }
        catch (ArgumentException) { }
        Console.WriteLine($"Synthetic saved fence={start.Fence}, future fence accepted={future}");
        using (var db = SqliteRuntime.Open(path,false))
        {
            // Unknown baseline markers must never assert absence or silently carry the preceding value forward.
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_set(payload,'$.Updates[0].IsBaseline',1) WHERE commit_id=2");
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].IsBaseline') WHERE commit_id=4");
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].Values') WHERE commit_id=6");
        }
        var early = await reader.HistoricalBalancesAsync(range, Item, Bag, Day, Utc, fence:2);
        Console.WriteLine($"Numeric baseline marker: {early.Points[2].Status}, quantity {early.Points[2].Quantity}.");
        var observed = await reader.HistoricalBalancesAsync(range, Item, Bag, Day, Utc);
        var output = Path.Combine(directory,"result.json");
        var facts = new {Synthetic=true,FutureFenceAccepted=future,Saved=start.Fence,
            Valid=start.Points.Select(p=>p.Quantity),Values=observed.Points.Select(p=>new {p.Quantity,Status=p.Status.ToString(),p.Commit})};
        Console.WriteLine(output); Console.WriteLine(JsonSerializer.Serialize(facts));
        await File.WriteAllTextAsync(output,JsonSerializer.Serialize(facts));
        check(!future, "A future commit was accepted as a fixed historical sampling limit.");
        check(start.Points.Select(p=>p.Quantity).SequenceEqual(new long?[]{null,8,0,12,0,3,0}), "Valid empty baselines lost known zeros.");
        foreach(var i in new[]{2,4,6}) check(observed.Points[i].Status==HistoricalBalanceStatus.MissingOriginal &&
            observed.Points[i].Commit == i && observed.Points[i].Quantity is null, "Incomplete baseline became a fact.");
        check(early.Points.Skip(2).All(p => p.Quantity is null && p.Status == HistoricalBalanceStatus.MissingOriginal),
            "Invalid proof recovered without a subsequent applicable record.");
        var empty = await reader.HistoricalBalancesAsync(range, Item, Bag, Day, Utc, fence:0);
        check(empty.Points.All(p=>p.Status==HistoricalBalanceStatus.NeverObserved && p.Quantity is null && !p.CanInspect),
            "Zero fence exposed a point or an original.");
        var futureFile = Path.Combine(directory, "future.csv");
        try { await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader, start with{Fence=start.Fence+1}, futureFile);
            check(false, "Future balance export succeeded."); }
        catch(ArgumentException) { check(!File.Exists(futureFile), "Invalid future export published a file."); }
        foreach (var commit in new[]{2,6})
        {
            var detail = await reader.DetailAsync(commit);
            check(detail.UnreadableOriginal && detail.Original is null && detail.Item.Commit==commit && detail.Decisions.Length==1,
                "Malformed payload hid the original record and decision or became an empty assertion.");
        }
        var badCsv = Path.Combine(directory,"incomplete.csv");
        try { await LedgerDataManagement.ExportCsvAsync(reader,new(range),badCsv); check(false,"Unreadable original was silently omitted."); }
        catch(InvalidDataException)
        {
            check(!File.Exists(badCsv) && !Directory.EnumerateFiles(directory,"*.partial-*").Any(), "Failed raw export leaked data.");
        }
        var pointsFile = Path.Combine(directory,"points.csv");
        await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader,observed,pointsFile);
        var rows = MoneyHistoryScenarios.Csv(pointsFile);
        check(rows.Length==8 && rows.All(r=>r.Length==16) &&
            rows.Skip(1).Count(r=>r[9]==""&&r[10]=="MissingOriginal")==3 &&
            rows.Skip(1).Any(r=>r[9]=="12"&&r[14]=="1") && rows.Skip(1).Any(r=>r[9]=="3"&&r[14]=="0"),
            "Historical export lost unknown values or their independent units.");
        await BrowserAsync(path,directory,check);
        await CalendarParityAsync(directory,check);
        await OriginalProofAsync(directory,check);
    }

    private static async Task BrowserAsync(string path,string directory,Action<bool,string> check)
    {
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken heldToken=default;
        var browser=new LedgerBrowser(saveAnnotation:async(_,_,token)=>{
            heldToken=token;entered.TrySetResult();await release.Task;throw new OperationCanceledException();
        });
        var target=Path.Combine(directory,"browser.csv");
        try
        {
            check(!browser.TryLoadHistoricalBalances(browser.State,Item,Bag,Day),"Unprepared ledger admitted a history request.");
            browser.Open(path,Character,LedgerPurpose.Offline);await browser.PendingOperation;
            var range=new HistoryRange(At.AddDays(-170),At.AddDays(6));
            browser.Refresh(new(range),false);await browser.PendingOperation;
            var prepared=browser.State;
            check(prepared.Error is null && !browser.TryLoadHistoricalBalances(prepared with{},Item,Bag,Day) &&
                !browser.TryLoadHistoricalBalances(prepared,Item,new("character",77,0),Day) &&
                !browser.TryLoadHistoricalBalances(prepared,Item,Bag,(StatisticsPeriod)999) &&
                !browser.TryLoadHistoricalBalances(prepared,default,Bag,Day) &&
                !browser.TryExportHistoricalBalances(prepared,target), "Bad asset, owner, period or equal-value frame was admitted.");
            check(browser.TryLoadHistoricalBalances(prepared,Item,Bag,Day),"Current balance selection rejected.");
            await browser.PendingOperation;
            var frame=browser.State;
            var page=frame.HistoricalBalances!;
            var known=page.Points.First(p=>p.Commit==3);
            var unproven=page.Points.First(p=>p.Commit==2);
            check(page.Fence==6 && page.OlderWindowToUtc is not null && known.CanInspect && unproven.CanInspect,
                "Balance inspection page did not preserve its snapshot.");
            check(!browser.TryOpenBalanceOriginal(frame,known with{}) && !browser.TryOpenBalanceOriginal(frame,page.Points[0]) &&
                !browser.TryOpenBalanceOriginal(frame with{},known), "Cloned or missing sample opened an original.");
            check(browser.TryOpenOriginal(frame.Dashboard!,1),"Independent number lookup rejected.");
            await browser.PendingOperation;
            check(!browser.TryOpenBalanceOriginal(frame,known) && browser.TryOpenBalanceOriginal(browser.State,known),
                "Stale click replaced a newer number lookup, or current point was rejected.");
            await browser.PendingOperation;
            var inspected=browser.State;
            check(inspected.BalanceOriginal is {Commit:3,Detail.Original.Updates.Length:1} &&
                inspected.BalanceOriginal.Detail.Original.Updates[0].Values.Single().After==12 &&
                inspected.OriginalLookup?.Commit==1 && ReferenceEquals(inspected.HistoricalBalances,page) &&
                inspected.BalanceOriginal.Fence==page.Fence && inspected.Filter.Range==range,
                "Sample inspection replaced history selection or changed calendar/fence.");
            check(browser.TryOpenBalanceOriginal(inspected,unproven), "Cannot inspect a missing baseline marker.");
            await browser.PendingOperation;
            check(browser.State.BalanceOriginal is {Commit:2,Detail.UnreadableOriginal:true} &&
                browser.State.Error is null && !browser.TryCloseBalanceOriginal(inspected) &&
                browser.TryCloseBalanceOriginal(browser.State) && browser.State.BalanceOriginal is null &&
                browser.State.OriginalLookup?.Commit==1, "Closing an unreadable sample hid or altered a distinct original.");
            var last=browser.State;
            browser.SaveAnnotation(last.Rows.First(r=>r.Commit==3),0,UserClassification.Other,"synthetic hold, no write");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var operation=browser.PendingOperation;
            foreach(var drawn in new[]{last,browser.State})
            {
                check(!browser.TryLoadHistoricalBalances(drawn,Item,Bag,Day,true) &&
                    !browser.TryNextHistoricalBalances(drawn) && !browser.TryExportHistoricalBalances(drawn,target) &&
                    !browser.TryOpenBalanceOriginal(drawn,known) && !browser.TryCloseBalanceOriginal(drawn) &&
                    !heldToken.IsCancellationRequested && ReferenceEquals(operation,browser.PendingOperation),
                    "A balance action cancelled a held user operation.");
            }
            release.TrySetResult();await operation;
            check(browser.TryOpenBalanceOriginal(browser.State,known),"Held-operation rejection blocked fresh inspection.");
            await browser.PendingOperation;
            check(browser.TryNextHistoricalBalances(browser.State),"Older balance window was not admitted.");
            await browser.PendingOperation;
            check(browser.State.BalanceOriginal is null && browser.State.HistoricalBalances?.Fence==page.Fence &&
                !browser.TryOpenBalanceOriginal(browser.State,known) && !browser.TryNextHistoricalBalances(browser.State),
                "Paging retained an old point or stepped beyond the range.");
            check(browser.TryNextHistoricalBalances(browser.State,true),"First-window action rejected.");
            await browser.PendingOperation;
            check(browser.TryExportHistoricalBalances(browser.State,target),"Current historical export rejected.");
            await browser.PendingOperation;
            check(browser.State.Error is null && File.Exists(target) && browser.State.CsvProgress is null,
                "Admitted historical export did not finish.");
            var old=browser.State;
            browser.Refresh();await browser.PendingOperation;
            check(browser.State.HistoricalBalances is null && browser.State.BalanceOriginal is null &&
                !browser.TryLoadHistoricalBalances(old,Item,Bag,Day), "Same-fence refresh admitted a stale action.");
        }
        finally {release.TrySetResult();await browser.StopAsync();}
        check(!browser.TryLoadHistoricalBalances(browser.State,Item,Bag,Day),"Stopped browser changed selection.");
    }

    // Straightforward replay per endpoint is deliberately independent of the
    // production streaming scan. Include exact boundaries and unrelated decisions.
    private static async Task CalendarParityAsync(string directory,Action<bool,string> check)
    {
        var path=Path.Combine(directory,"clock.db");
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var rows=new List<(long Commit,DateTimeOffset Time,long? Quantity,bool Relevant,bool Baseline)>();
        var unrelated=new AssetKey(AssetNamespace.EventItem,42);
        await using(var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline))
        {
            long quantity=0,other=0;
            for(int i=0;i<401;i++)
            {
                var time=At.AddHours(9*i + (i%17==11 ? -49 : i%29==6 ? 29 : 0));
                var baseline=i%41==0;
                var empty=baseline&&i%82==0;
                var relevant=baseline||i%3!=0;
                var selected=relevant?Item:unrelated;
                var value=new BalanceValue(selected, "Test",false,baseline?null:relevant?quantity:other,i+10);
                if(baseline)other=0;
                if(relevant)quantity=empty?0:value.After;else other=value.After;
                var first=new DomainUpdate(new("character",Character.ContentId,7),i+1,true,true,[]);
                var change=new DomainUpdate(Bag,1,baseline,true,empty?[]:[value]);
                if(writer.TryEnqueue(new(Character,new(session.Id,"balance-clock",i+1),time,i,"synthetic",
                    "calendar reference",[first,change],[]))!=AdmissionResult.Accepted)throw new InvalidOperationException("Clock fixture rejected.");
                rows.Add((i+1,time,quantity,relevant,baseline));
            }
            await writer.FlushAsync();
        }
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        var range=new HistoryRange(At.AddDays(-3),At.AddDays(157));
        var zones=new[]{Utc,TimeZoneInfo.CreateCustomTimeZone("Synthetic KST",TimeSpan.FromHours(9),"Synthetic KST","Synthetic KST")};
        var conflict=false;
        foreach(var period in Enum.GetValues<StatisticsPeriod>())
        foreach(var zone in zones)
        foreach(var limit in new[]{0,1,42,110,307,401})
        {
            DateTimeOffset? end=null;
            do
            {
                var page=await reader.HistoricalBalancesAsync(range,Item,Bag,period,zone,windowToUtc:end,fence:limit);
                bool matches=true;
                foreach(var p in page.Points)
                {
                    bool passedBoundary=false,crossed=false,baseline=false;
                    long? quantity=null,commit=null;
                    foreach(var row in rows.Take(limit))
                    {
                        if(row.Time>=p.AsOfUtc){passedBoundary=true;continue;}
                        if(passedBoundary)crossed=true;
                        if(!row.Relevant)continue;
                        commit=row.Commit;quantity=row.Quantity;baseline=row.Baseline;
                    }
                    conflict|=crossed;
                    var status=crossed?HistoricalBalanceStatus.ClockConflict:commit.HasValue?HistoricalBalanceStatus.LastKnown:HistoricalBalanceStatus.NeverObserved;
                    matches&=p.Status==status && p.Quantity==(crossed?null:quantity) && p.Commit==commit &&
                        p.IsBaseline==baseline && p.CanInspect==(!crossed&&commit.HasValue);
                }
                check(matches,$"Independent clock replay differed for {period}, {zone.Id}, {limit}, end {end}.");
                end=page.OlderWindowToUtc;
            }while(end.HasValue);
        }
        check(conflict,"Clock replay did not exercise a reversal.");
    }

    private static async Task OriginalProofAsync(string directory,Action<bool,string> check)
    {
        var path=Path.Combine(directory,"baseline-proof.db");
        var session=new LedgerSession(Guid.NewGuid(),Character);
        var other=new AssetKey(AssetNamespace.Item,77);
        var range=new HistoryRange(At,At.AddDays(10));
        await using(var writer=await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline))
        {
            for(var i=1;i<=10;i++)
            {
                var domain=new DomainUpdate(Bag,i,true,true,[new(i==10?Item:other,"Saved",false,null,100+i)]);
                if(writer.TryEnqueue(new(Character,new(session.Id,"baseline-proof",i),At.AddDays(i-1),i,"offline",
                    "synthetic label check",[domain],[]))!=AdmissionResult.Accepted)throw new InvalidOperationException("Proof fixture rejected.");
            }
            await writer.FlushAsync();
        }
        using(var db=SqliteRuntime.Open(path,false))
        {
            var edits=new[]{"json_set(payload,'$.Updates[0].IsBaseline','true')",
                "json_set(payload,'$.Updates[0].IsBaseline',null)",
                "json_set(payload,'$.Updates[0].Values',json('[]'))",
                "json_set(payload,'$.Updates[0].Domain.Container',1)",
                "json_set(payload,'$.Updates[0].Verified',json('false'))",
                "json_set(payload,'$.Updates[0].Values[0].Asset.Id',42)",
                "json_set(payload,'$.Updates[0].Values[0].Asset.Id',0)",
                "json_set(payload,'$.Updates[0].Values',json('{}'))",
                "payload","NULL"};
            for(int i=0;i<edits.Length;i++)
                SqliteRuntime.Execute(db,"UPDATE Observations SET payload="+edits[i]+" WHERE commit_id=$id",("$id",i+1));
        }
        var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
        var all=await reader.HistoricalBalancesAsync(range,Item,Bag,Day,Utc);
        for(int i=1;i<=8;i++)
            check(all.Points[i] is {Status:HistoricalBalanceStatus.MissingOriginal,Quantity:null,IsBaseline:false} &&
                all.Points[i].Commit==i,"Invalid or mismatched complete-domain proof became a zero.");
        check(all.Points[9] is {Quantity:0,IsBaseline:true,IsCurrency:null} &&
            all.Points[10] is {Quantity:110,IsBaseline:false,IsCurrency:null,Status:HistoricalBalanceStatus.LastKnown},
            "Valid absence or an explicit normalized quantity with missing labels changed.");
        using(var db=SqliteRuntime.Open(path,false))SqliteRuntime.Execute(db,"DROP INDEX ix_decisions_domain");
        check((await reader.HistoricalBalancesAsync(range,Item,Bag,Day,Utc)).Points.SequenceEqual(all.Points),
            "Legacy index fallback changed evidence or labels.");
    }
}
