using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class OriginalEvidenceScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea,9875);
    private static readonly LedgerDomain Bag = new("character",Character.ContentId,0);
    private static readonly LedgerDomain Wallet = new("character",Character.ContentId,2000);
    private static readonly AssetKey Gil = new(AssetNamespace.Item,1);
    private static readonly AssetKey Item = new(AssetNamespace.Item,120);
    private static readonly DateTimeOffset At = new(2026,5,1,0,0,0,TimeSpan.Zero);

    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var folder = Path.Combine(root,"original-evidence");
        var path = Path.Combine(folder,"ledger.db");
        var session = new LedgerSession(Guid.NewGuid(),Character);
        var reader = new LedgerReader(path,Character,LedgerPurpose.Offline);
        var range = new HistoryRange(At,At.AddDays(1));
        await using (var writer = await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline))
        {
            int sequence = 0;
            FlowLeg Leg(FlowKind kind, bool outward, long amount, bool verified = true) =>
                new(Wallet,Gil,"Unit proof",true,kind,amount,Confidence.Unclassified,verified,"synthetic",outward);
            void Save(DomainUpdate[] updates, params FlowLeg[] legs)
            {
                ++sequence;
                var captured = new CaptureEnvelope(Character,new(session.Id,"original-evidence",sequence),At.AddMinutes(sequence),
                    sequence,"offline","synthetic original proof",[..updates],[..legs]);
                if(writer.TryEnqueue(captured)!=AdmissionResult.Accepted) throw new InvalidOperationException("Original fixture rejected.");
            }
            Save([new(Bag,1,true,true,[]),new(Wallet,1,true,true,[new(Gil,"Gil",true,null,100)])]);
            Save([new(Bag,1,false,true,[new(Item,"Item",false,0,3)]),new(Wallet,1,false,true,[new(Gil,"Gil",true,100,120)])],
                Leg(FlowKind.Unknown,false,20));
            Save([new(Wallet,1,false,true,[new(Gil,"Gil",true,109,104)])],Leg(FlowKind.Unknown,true,5));
            Save([new(Wallet,2,true,true,[new(Gil,"Gil",true,null,0)])]);
            Save([new(Bag,2,true,true,[new(Item,"Item",false,null,4),new(Gil,"Coin item",false,null,9)]),
                new(Wallet,3,true,true,[new(Gil,"Gil",true,null,42)])]);
            Save([],Leg(FlowKind.Conversion,true,12),Leg(FlowKind.Transfer,false,20),Leg(FlowKind.Unknown,true,31),
                Leg(FlowKind.Acquisition,false,5),Leg(FlowKind.Expenditure,false,17),Leg(FlowKind.Unknown,false,4,false));
            Save([],Leg(FlowKind.Conversion,false,6),Leg(FlowKind.Unknown,true,7),Leg(FlowKind.Transfer,true,8));
            Save([new(Wallet,4,true,true,[])]);
            await writer.FlushAsync();
        }
        using (var db = SqliteRuntime.Open(path,false))
        {
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].Values[0].IsCurrency','$.Updates[0].Verified') WHERE commit_id=4");
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].IsBaseline','$.Updates[0].Values[1].IsCurrency') WHERE commit_id=5");
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Flows[0].IsCurrency','$.Flows[0].IsOutflow','$.Flows[0].QuantityVerified','$.Flows[1].IsOutflow') WHERE commit_id=7");
        }
        var csv = Path.Combine(folder,"original.csv");
        await LedgerDataManagement.ExportCsvAsync(reader,new(range),csv);
        var rows = MoneyHistoryScenarios.Csv(csv);
        var lines = rows.Skip(1).ToArray();
        var zero = lines.Single(r=>r[1]=="4");
        var missing = lines.First(r=>r[1]=="7");
        var findings = new {Synthetic=true,Currency=zero[11],After=zero[13],FlowUnit=missing[11],Kind=missing[7],
            Marker=lines.First(r=>r[1]=="5")[7],Rows=lines.Length};
        Console.WriteLine(JsonSerializer.Serialize(findings));
        await File.WriteAllTextAsync(Path.Combine(folder,"proof.json"),JsonSerializer.Serialize(findings));
        check(zero[11]=="" && zero[13]=="0", "Missing unit was exported as item or zero was dropped.");
        check(missing[11]=="" && missing[7]=="Conversion","CSV invented the unit or direction of an incomplete leg.");
        check(rows.All(r=>r.Length==23) && rows[0][11]=="currency" && rows[0][15]=="quantity_verified" && rows[0][22]=="user_edited_utc",
            "Original export moved the established columns.");
        check(lines.Length==20 && lines.Count(r=>r[1]=="1")==1 && lines.Count(r=>r[1]=="2")==3 &&
            lines.Count(r=>r[1]=="6")==6 && lines.Count(r=>r[1]=="7")==3, "Original row count changed.");
        check(lines.Single(r=>r[1]=="1") is [..] first && first[7]=="baseline" && first[11]=="1" && first[13]=="100" &&
            first[15]=="1","Empty prefix shifted the stored baseline decision.");
        check(lines.Where(r=>r[1]=="2").Select(r=>r[11]).SequenceEqual(["0","1","1"]) &&
            lines.Where(r=>r[1]=="2").All(r=>r[15]=="1"), "Multiple domains lost their own applied state or typed labels.");
        check(lines.Where(r=>r[1]=="3").All(r=>r[15]=="0" && r[17]=="1"), "Rejected quantity or flow was exported as verified.");
        check(lines.Where(r=>r[1]=="5").Select(r=>r[7]).SequenceEqual(["","","baseline"]) &&
            lines.Where(r=>r[1]=="5").Select(r=>r[11]).SequenceEqual(["0","","1"]), "Missing baseline or unit inherited a sibling label.");
        check(lines.Where(r=>r[1]=="6").Select(r=>r[7]).SequenceEqual(["Conversion:out","Transfer:in","Unknown","Acquisition","Expenditure","Unknown"]) &&
            lines.Where(r=>r[1]=="6").Select(r=>r[15]).SequenceEqual(["1","1","1","1","1","0"]), "Known directions or stored flow verification changed.");
        check(lines.Single(r=>r[1]=="8")[13]=="" && lines.Single(r=>r[1]=="8")[7]=="", "Empty update became an explicit quantity.");
        var history = await reader.HistoryAsync(new(range));
        foreach (var item in history.Items)
        {
            var detail = await reader.DetailAsync(item.Commit);
            var group = await reader.ActivityDetailAsync(item.Commit,history.Fence,history.Dataset,history.Revision);
            var grouped = group.Records.Single(r=>r.Item.Commit==item.Commit);
            check(detail.Original is not null && !detail.UnreadableOriginal && detail.UpdateEvidence.Length==detail.Original.Updates.Length &&
                detail.FlowEvidence.Length==detail.FlowVerified.Length && detail.FlowVerified.Length==detail.Original.Flows.Length,
                "Original shape and proof lengths diverged.");
            check(grouped.FlowEvidence.SequenceEqual(detail.FlowEvidence) &&
                grouped.UpdateEvidence.SelectMany(u=>u.Values).SequenceEqual(detail.UpdateEvidence.SelectMany(u=>u.Values)),
                "Original and grouped readers attributed different stored decisions.");
            check(detail.FlowVerified.SequenceEqual(detail.FlowEvidence.Select(p=>p.Verified==true)) &&
                detail.FlowEvidence.All(p=>p.Verified is not null) &&
                detail.UpdateEvidence.SelectMany(u=>u.Values).All(p=>p.Applied is not null), "A well-aligned stored decision was lost.");
        }
        var baseline = await reader.DetailAsync(1);
        check(baseline.UpdateEvidence is [{IsBaseline:true,Applied:true,Values.IsEmpty:true},
            {IsBaseline:true,Assertion:true,Applied:true,Values:[{IsCurrency:true,Applied:true}]}], "Empty snapshot consumed the wrong ordinal.");
        var plus = await reader.DetailAsync(2);
        check(plus.UpdateEvidence is [{IsBaseline:false,Values:[{IsCurrency:false,Applied:true}]},
            {IsBaseline:false,Values:[{IsCurrency:true,Applied:true}]}] && plus.FlowEvidence is [{Assertion:true,Verified:true,IsOutflow:false}],
            "Incremental evidence was assigned to a different asset.");
        var rejected = await reader.DetailAsync(3);
        check(rejected is {Item.HasGap:true,UpdateEvidence:[{Assertion:true,Applied:false,Values:[{Applied:false}]}],
            FlowEvidence:[{Assertion:true,Verified:false,IsOutflow:true}]} && rejected.Decisions.Length==1,
            "Original assertion replaced persisted rejection.");
        var typed = await reader.DetailAsync(4);
        check(typed.UpdateEvidence is [{Assertion:null,Applied:true,Values:[{IsCurrency:null,Applied:true}]}] &&
            typed.Original!.Updates.Single().Values.Single().After==0, "Missing flags erased a known original zero.");
        var mixed = await reader.DetailAsync(5);
        check(mixed.UpdateEvidence is [{IsBaseline:null,Assertion:true,Values:[{IsCurrency:false},{IsCurrency:null}]},
            {IsBaseline:true,Applied:true,Values:[{IsCurrency:true,Applied:true}]}], "Missing flag contaminated the next domain.");
        var signed = await reader.DetailAsync(6);
        var expected = new[]{true,false,true,false,true,false};
        for(var i=0;i<expected.Length;i++)
        {
            check(signed.FlowEvidence[i].Outward(signed.Original!.Flows[i].Kind)==expected[i], "Flow sign differs from its original kind.");
            check(signed.FlowEvidence[i].IsCurrency==true && signed.FlowEvidence[i].Verified==(i<5), "Signed amount lost saved unit or verification.");
        }
        var uncertain = await reader.DetailAsync(7);
        check(uncertain.FlowEvidence is [{Assertion:null,IsCurrency:null,IsOutflow:null,Verified:true},
            {IsCurrency:true,IsOutflow:null},{IsCurrency:true,IsOutflow:true}] &&
            uncertain.FlowEvidence[0].Outward(FlowKind.Conversion) is null && uncertain.FlowEvidence[1].Outward(FlowKind.Unknown) is null,
            "An omitted direction became an inflow.");
        var empty = await reader.DetailAsync(8);
        check(empty.UpdateEvidence is [{IsBaseline:true,Applied:true,Values.IsEmpty:true}], "Complete empty baseline lost its decision.");
        var browser = new LedgerBrowser();
        try
        {
            browser.Open(path,Character,LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(new(range),false); await browser.PendingOperation;
            var view = browser.State;
            check(browser.TryOpenOriginal(view.Dashboard!,3), "Rejected evidence could not be inspected."); await browser.PendingOperation;
            check(browser.State.OriginalLookup?.Detail?.FlowEvidence is [{Assertion:true,Verified:false}] &&
                browser.State.Error is null, "Number-based detail promoted a rejected assertion.");
            check(browser.TryLoadWalletBalances(browser.State,StatisticsPeriod.Day), "Saved wallet rejected."); await browser.PendingOperation;
            var wallet = browser.State;
            check(wallet.WalletBalances?.Points[^1] is {Status:HistoricalBalanceStatus.UnprovenUnit,Commit:8} &&
                browser.TryOpenBalanceOriginal(wallet,wallet.WalletBalances.Points[^1],true), "Typed wallet lost empty baseline proof.");
            await browser.PendingOperation;
            check(browser.State.WalletOriginal?.Detail?.UpdateEvidence is [{IsBaseline:true,Values.IsEmpty:true}] &&
                browser.State.OriginalLookup?.Detail?.Item.Commit==3, "Opening wallet evidence replaced a separate original.");
        }
        finally { await browser.StopAsync(); }
        await DamagedAsync(reader,path,folder,range,check);
    }

    private static async Task DamagedAsync(LedgerReader reader,string path,string folder,HistoryRange range,Action<bool,string> check)
    {
        // Change only the synthetic fixture. A hole must never shift the next assertion or verify an unrelated row.
        using (var db=SqliteRuntime.Open(path,false))
        {
            SqliteRuntime.Execute(db,"DELETE FROM Decisions WHERE commit_id=1 AND ordinal=0");
            SqliteRuntime.Execute(db,"UPDATE QuantityChanges SET after_qty=999 WHERE commit_id=2 AND ordinal=0");
            SqliteRuntime.Execute(db,"UPDATE Decisions SET domain='other' WHERE commit_id=3 AND ordinal=0");
            SqliteRuntime.Execute(db,"UPDATE QuantityChanges SET applied=0 WHERE commit_id=4");
            SqliteRuntime.Execute(db,"DELETE FROM QuantityChanges WHERE commit_id=5 AND ordinal=1");
            SqliteRuntime.Execute(db,"DELETE FROM Flows WHERE commit_id=6 AND ordinal=1");
            SqliteRuntime.Execute(db,"UPDATE Flows SET quantity=999 WHERE commit_id=6 AND ordinal=3");
            SqliteRuntime.Execute(db,"UPDATE Flows SET domain='other' WHERE commit_id=6 AND ordinal=4");
            SqliteRuntime.Execute(db,"UPDATE Flows SET outflow=0 WHERE commit_id=7 AND ordinal=2");
        }
        check((await reader.DetailAsync(1)).UpdateEvidence is [{Applied:null},{Applied:true}], "Missing empty decision shifted the next domain.");
        check((await reader.DetailAsync(2)).UpdateEvidence is [{Values:[{Applied:null}]},{Values:[{Applied:true}]}], "Quantity mismatch was marked applied.");
        check((await reader.DetailAsync(3)).UpdateEvidence is [{Applied:null,Values:[{Applied:null}]}], "Foreign domain decision was shown as current.");
        check((await reader.DetailAsync(4)).UpdateEvidence is [{Values:[{Applied:null}]}], "Conflicting saved evidence became a definite decision.");
        check((await reader.DetailAsync(5)).UpdateEvidence is [{Values:[{Applied:true},{Applied:null}]},{Values:[{Applied:true}]}],
            "Missing quantity reassigned the next value.");
        var broken = await reader.DetailAsync(6);
        check(broken.FlowEvidence.Select(p=>p.Verified).SequenceEqual(new bool?[]{true,null,true,null,null,false}) &&
            broken.FlowVerified.SequenceEqual([true,false,true,false,false,false]), "Missing or mismatched flow proof shifted a later leg.");
        check((await reader.DetailAsync(7)).FlowEvidence[2] is {IsOutflow:true,Verified:null}, "Mismatched outflow was verified.");
        var csv = Path.Combine(folder,"unmatched.csv");
        await LedgerDataManagement.ExportCsvAsync(reader,new(range),csv);
        var rows = MoneyHistoryScenarios.Csv(csv).Skip(1).ToArray();
        check(rows.Where(r=>r[1]=="6").Select(r=>r[15]).SequenceEqual(["1","","1","","","0"]),
            "Export compacted or fabricated flow decisions.");
        check(rows.Where(r=>r[1]=="5").Select(r=>r[15]).SequenceEqual(["1","","1"]) &&
            rows.Where(r=>r[1]=="2").Select(r=>r[15]).SequenceEqual(["","1","1"]), "Export used only a domain-level decision for a mismatched quantity.");
        using(var db=SqliteRuntime.Open(path,false))
        {
            SqliteRuntime.Execute(db,"UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].Values[0].After') WHERE commit_id=4");
            SqliteRuntime.Execute(db,"UPDATE Observations SET payload=json_remove(payload,'$.Flows[0].Kind') WHERE commit_id=6");
            SqliteRuntime.Execute(db,"UPDATE Observations SET payload=json_remove(payload,'$.Flows[0].Confidence') WHERE commit_id=7");
        }
        foreach(var commit in new[]{4,6,7})
            check(await reader.DetailAsync(commit) is {UnreadableOriginal:true,Original:null},"Missing required scalar became a default.");
        var invalid = Path.Combine(folder,"invalid.csv");
        try {await LedgerDataManagement.ExportCsvAsync(reader,new(range),invalid);check(false,"Partial original was published.");}
        catch(InvalidDataException) {check(!File.Exists(invalid) && !Directory.EnumerateFiles(folder,"*.partial-*").Any(),"Incomplete CSV was left on disk.");}
    }
}
