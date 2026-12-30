using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static partial class MoneyBonusSetScenarios
{
    public static async Task SavedCausesAsync(string root, Action<bool,string> check)
    {
        var folder = Path.Combine(root, "saved-causes");
        var count = 0;
        void Verify(bool passed, string detail) { check(passed,detail); count++; }
        foreach (var triple in new[] { false,true })
        {
            await using var f = await Fixture.Create(Path.Combine(folder,triple ? "three" : "two"),triple:triple);
            CheckSavedPlans(f,Verify);
            var earlier = await f.Reader.HistoryAsync(f.All);
            var q = earlier.Items.Single(i=>i.Id==f.Quantity.Id);
            var baseline = earlier.Items.Single(i=>i.Id.Source==CharacterInventoryProjector.Source && i.Commit!=q.Commit);
            var logs = earlier.Items.Where(i=>i.Id.Source==CauseLogContracts.LogSource).OrderBy(i=>i.Commit).ToArray();
            var flow = Build(f.Quantity,f.Originals);
            Verify((await f.Reader.DetailAsync(q.Commit)).SavedCauses.IsEmpty,"Nearby logs became links before classification.");
            Verify(await f.Store(flow),"Valid saved source fixture rejected.");
            var selected = await f.Reader.HistoryAsync(f.All);
            var derived = selected.Items.Single(i=>i.Id==flow.Id);
            var members = new[]{ q,derived }.Concat(logs).ToArray();
            Verify((await f.Reader.DetailAsync(baseline.Commit)).SavedCauses.IsEmpty,"Starting balance acquired a cause.");
            Verify((await f.Reader.DetailAsync(q.Commit,fence:earlier.Fence)).SavedCauses.IsEmpty,"Old quantity lookup saw a later saved classification.");
            foreach (var log in logs)
            {
                var raw = await f.Reader.DetailAsync(log.Commit,fence:earlier.Fence);
                Verify(raw.RecordedCauseLog?.Id==log.Id && raw.SavedCauses.IsEmpty,"Old raw log omitted numbers or saw a later group.");
            }
            void VerifyProof(ObservationDetail row)
            {
                Verify(row.SavedCauses.Length==1 && !row.SavedCausesLimited && row.OriginalIdentityMatches,"Missing, partial or duplicated proof for "+row.Item.Commit);
                var proof = row.SavedCauses.Single();
                Verify(proof.Quantity.Item==q && proof.Classification.Item==derived &&
                    proof.Logs.Select(l=>l.Item).SequenceEqual(logs),"Proof references wrong originals.");
                Verify(proof.Classification.Original!.Flows.All(l=>l.Confidence==Confidence.Estimated) &&
                    proof.Logs.Sum(l=>l.RecordedCauseLog!.Quantity)==(triple ? 16820 : 16320),"Changed amount or confidence.");
                Verify(proof.Logs.All(l=>l.SavedCauses.IsEmpty) && proof.Quantity.SavedCauses.IsEmpty &&
                    proof.Classification.SavedCauses.IsEmpty,"Linked originals recurse.");
                Verify(proof.Quantity.Original!.Updates.Any(u=>u.Domain==Bag && u.Values[0].After==60),"Separate simultaneous quantity lost.");
            }
            foreach (var member in members)
                VerifyProof(await f.Reader.DetailAsync(member.Commit,dataset:selected.Dataset,revision:selected.Revision,fence:selected.Fence));
            var activity = await f.Reader.ActivityDetailAsync(q.Commit,selected.Fence,selected.Dataset,selected.Revision);
            Verify(activity.Records.Length==members.Length,"Group membership changed.");
            foreach (var row in activity.Records) VerifyProof(row);
            Verify(activity.Records.All(r=>ReferenceEquals(r.SavedCauses[0],activity.Records[0].SavedCauses[0])),
                "Group duplicated original payloads.");
            var browser = new LedgerBrowser();
            try
            {
                browser.Open(f.Path,Character,LedgerPurpose.Offline); await browser.PendingOperation;
                browser.Refresh(new(f.All.Range,99999),false); await browser.PendingOperation;
                var prepared=browser.State;
                Verify(prepared.Rows.IsEmpty && prepared.Activities.IsEmpty,"Fixture requires out-of-filter originals.");
                foreach (var member in members)
                {
                    Verify(browser.TryOpenOriginal(prepared.Dashboard!,member.Commit),"Explicit proof lookup was rejected.");
                    await browser.PendingOperation;
                    var result=browser.State;
                    Verify(result.OriginalLookup?.Detail?.SavedCauses.Single().Classification.Item==derived &&
                        ReferenceEquals(prepared.Dashboard,result.Dashboard) && result.Rows==prepared.Rows &&
                        result.Activities==prepared.Activities && prepared.Filter==result.Filter,"Proof lookup changed view or lost evidence.");
                }
                browser.Refresh(f.All,false); await browser.PendingOperation;
                browser.Expand(derived.Commit); await browser.PendingOperation;
                Verify(browser.State.Detail?.SavedCauses.Single().Quantity.Item==q,"Raw detail lost linked evidence.");
                browser.ExpandActivity(q.Commit); await browser.PendingOperation;
                Verify(browser.State.ActivityDetail?.Records.All(i=>i.SavedCauses.Length==1)==true &&
                    browser.State.NearbyCauseLogs?.Logs.Length==logs.Length,"Activity detail lost explicit links or separate nearby logs.");
            }
            finally { await browser.StopAsync(); }
            await f.DisposeAsync();
            using (var db=SqliteRuntime.Open(f.Path,false))
                SqliteRuntime.Execute(db,"DROP INDEX ix_cause_parent; DROP INDEX ix_cause_log; DROP INDEX ix_cause_log1; DROP INDEX ix_cause_log2; DROP INDEX ix_cause_log3;");
            foreach (var member in members) VerifyProof(await f.Reader.DetailAsync(member.Commit));
            using (var db=SqliteRuntime.Open(f.Path,true))
                Verify(SqliteRuntime.Long(db,"SELECT count(*) FROM sqlite_master WHERE name IN ('ix_cause_parent','ix_cause_log','ix_cause_log1','ix_cause_log2','ix_cause_log3')")==0,
                    "Reading evidence created optional indexes.");
        }
        foreach (var scenario in new[] { "buy","sell" })
        {
            await using var f=await Fixture.Create(Path.Combine(folder,scenario));
            var buy=scenario=="buy";
            var mono=Mono+30*Frequency;
            var parent=Q(f.Session,1,3,mono,116259,false) with
            {
                Updates=[new(Bag,1,false,true,[new(Tome,"Physical",false,60,buy?61:59)]),
                    new(Wallet,1,false,true,[new(Gil,"Gil",true,116259,buy?115844:116674)])],
                Flows=[]
            };
            var notification=L(f.Session,buy?1687u:1688u,1,20,mono) with
                { Asset=Tome, Gil=415, Actor=CauseActor.Unknown };
            var matcher=Matcher(f.Session); matcher.AddQuantity(parent); matcher.AddLog(notification);
            var matches=matcher.Advance(mono+Frequency*4);
            Verify(matches.Length==1,"Synthetic source matcher count "+scenario);
            await f.StoreRaw([parent,Raw(notification)]);
            foreach (var match in matches) Verify(await f.Store(match),"Writer rejected "+scenario);
            var history=await f.Reader.HistoryAsync(f.All);
            long Find(ObservationId id)=>history.Items.Single(i=>i.Id==id).Commit;
            var item=await f.Reader.DetailAsync(Find(parent.Id));
            Verify(item.SavedCauses.Length==matches.Length,"Missing or collapsed source proof "+scenario);
            var activity=await f.Reader.ActivityDetailAsync(Find(parent.Id),history.Fence,history.Dataset,history.Revision);
            Verify(activity.Records.Single(r=>r.Item.Id==parent.Id).SavedCauses.Length==matches.Length &&
                activity.Records.Where(r=>r.Item.Id!=parent.Id).All(r=>r.SavedCauses.Length==1),
                "Disjoint notification membership leaked between sources.");
            foreach (var match in matches)
            {
                var proof=(await f.Reader.DetailAsync(Find(match.Id))).SavedCauses.Single();
                Verify(proof.Logs.Length==1 && proof.Quantity.Item.Id==parent.Id && proof.Classification.Item.Id==match.Id,
                    "Multi-leg split evidence was duplicated or crossed.");
                var log=proof.Logs.Single();
                Verify((await f.Reader.DetailAsync(log.Item.Commit)).SavedCauses.Single().Classification.Item.Id==match.Id,
                    "Log points to an unrelated group.");
                Verify(proof.Classification.Original!.Flows.Single(l=>l.Asset==Gil).IsOutflow==buy &&
                        proof.Classification.Original.Flows.Single(l=>l.Asset==Tome).IsOutflow!=buy,
                    "Opposing NPC amount directions changed.");
                Verify(log.RecordedCauseLog is { Gil:415, Actor:CauseActor.Unknown } &&
                        proof.Classification.Original.Flows.All(l=>l.Confidence==Confidence.Estimated),
                    "Unknown NPC actor assumed or estimate lost.");
            }
        }

        foreach (var scenario in new[] { "unapplied","extra-log","competing-quantity","unknown-raw","far-raw" })
        {
            await using var f=await Fixture.Create(Path.Combine(folder,scenario),scenario);
            var claim=Build(f.Quantity,f.Originals.Select(l=>l with { Actor=CauseActor.Local }).ToArray());
            Verify(!await f.Store(claim),"Rejected fixture reported a valid classification.");
            var page=await f.Reader.HistoryAsync(f.All);
            foreach (var entry in page.Items)
                Verify((await f.Reader.DetailAsync(entry.Commit)).SavedCauses.IsEmpty,"Explicit IDs on rejected claim linked to originals.");
        }
        await using (var fixture=await Fixture.Create(Path.Combine(folder,"damaged")))
        {
            var claim=Build(fixture.Quantity,fixture.Originals);
            Verify(await fixture.Store(claim),"Failed to set up saved receipts for damage tests.");
            var page=await fixture.Reader.HistoryAsync(fixture.All);
            var q=page.Items.Single(row=>row.Id==fixture.Quantity.Id).Commit;
            var derived=page.Items.Single(row=>row.Id==claim.Id).Commit;
            var log=page.Items.Single(row=>row.Id==fixture.Originals.First().Id).Commit;
            await fixture.DisposeAsync();
            var cases = new Dictionary<string,string>
            {
                ["rejected"]="UPDATE Flows SET verified=0 WHERE commit_id=$d AND ordinal=0",
                ["gap"]="UPDATE Observations SET has_gap=1 WHERE commit_id=$d",
                ["unapplied"]="UPDATE QuantityChanges SET applied=0 WHERE commit_id=$q AND ordinal=0",
                ["before"]="UPDATE QuantityChanges SET before_qty=before_qty-1 WHERE commit_id=$q AND ordinal=0",
                ["quantity-unit"]="UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].Values[0].IsCurrency') WHERE commit_id=$q",
                ["flow-direction"]="UPDATE Observations SET payload=json_remove(payload,'$.Flows[1].IsOutflow') WHERE commit_id=$d",
                ["flow-amount"]="UPDATE Flows SET quantity=quantity+1 WHERE commit_id=$d AND ordinal=0",
                ["flow-receipt"]="UPDATE Observations SET payload=json_set(payload,'$.Flows[1].ReceiptId','00000000-0000-0000-0000-000000000000') WHERE commit_id=$d",
                ["flow-log"]="UPDATE Observations SET payload=json_set(payload,'$.Flows[1].CauseObservation',json_extract(payload,'$.Flows[0].CauseObservation')) WHERE commit_id=$d",
                ["flow-parent"]="UPDATE Observations SET payload=json_set(payload,'$.Flows[1].QuantityObservation','other') WHERE commit_id=$d",
                ["missing-log"]="UPDATE Observations SET payload=NULL WHERE commit_id=$l",
                ["log-identity"]="UPDATE Observations SET stable_id='other' WHERE commit_id=$l",
                ["quantity-identity"]="UPDATE Observations SET sequence=sequence+100 WHERE commit_id=$q",
                ["classification-identity"]="UPDATE Observations SET stable_id='other' WHERE commit_id=$d",
                ["log-evidence"]="UPDATE Observations SET evidence='other' WHERE commit_id=$l",
                ["quantity-clock"]="UPDATE Observations SET monotonic=monotonic+1 WHERE commit_id=$q",
                ["log-clock"]="UPDATE Observations SET monotonic=monotonic+1 WHERE commit_id=$l",
                ["classification-clock"]="UPDATE Observations SET monotonic=monotonic+1 WHERE commit_id=$d"
            };
            foreach (var (name,sql) in cases)
            {
                var path=Path.Combine(folder,"damaged",name+".db");
                File.Copy(fixture.Path,path);
                using (var db=SqliteRuntime.Open(path,false))
                {
                    using var mutation=SqliteRuntime.Command(db,sql,("$d",derived),("$q",q),("$l",log));
                    Verify(mutation.ExecuteNonQuery()==1,"Damage fixture missed row "+name);
                }
                var reader=new LedgerReader(path,Character,LedgerPurpose.Offline);
                foreach (var commit in new[] { q,derived,log })
                {
                    var row=await reader.DetailAsync(commit);
                    Verify(row.Item.Commit==commit && row.SavedCauses.IsEmpty,"Partial or damaged association published for "+name+" #"+commit);
                }
            }
        }
        var summary = new { Synthetic=true, Checks=count, ExplicitOnly=true, QuantityAndLogAndClassification=true };
        await File.WriteAllTextAsync(Path.Combine(folder,"summary.json"),JsonSerializer.Serialize(summary));
        Console.WriteLine(JsonSerializer.Serialize(summary));
    }
    private static string[] CheckSavedPlans(Fixture f, Action<bool,string> verify)
    {
        using var db=SqliteRuntime.Open(f.Path,true);
        var plan=new List<string>();
        foreach(var sql in new[]{ LedgerReader.SavedReferenceQuery(db,false), LedgerReader.SavedReferenceQuery(db,true),
            LedgerReader.SavedOriginalsSql })
        {
            using var query=SqliteRuntime.Command(db,"EXPLAIN QUERY PLAN "+sql,("$session",f.Session.Id.ToString("N")),
                ("$fence",LedgerWriter.MaximumCommit(db)),("$anchor",1),("$limit",128),("$id",f.Quantity.Id.ToString()),
                ("$ids",JsonSerializer.Serialize(new[]{f.Quantity.Id.ToString()})));
            using var rows=query.ExecuteReader();
            while(rows.Read())plan.Add(rows.GetString(3));
        }
        foreach(var seek in new[]{ "ix_cause_parent ","ix_cause_log ","ix_cause_log1 ","ix_cause_log2 ","ix_cause_log3 " })
            verify(plan.Any(line=>line.StartsWith("SEARCH d USING INDEX "+seek,StringComparison.Ordinal) &&
                line.Contains("<expr>=?",StringComparison.Ordinal)), "Saved proof query missed "+seek+string.Join("/",plan));
        verify(plan.Any(line=>line.StartsWith("SEARCH o USING INDEX",StringComparison.Ordinal) &&
            line.Contains("stable_id=?",StringComparison.Ordinal)),"Original did not seek the stable ID: "+string.Join("/",plan));
        return plan.ToArray();
    }

    private static async Task MeasureSavedLookupsAsync(Fixture f, int count, string root, Action<bool,string> check)
    {
        var plan=CheckSavedPlans(f,check);
        var elapsed=new Dictionary<string,List<double>>();
        long rows;
        using (var db=SqliteRuntime.Open(f.Path,true))
        {
            rows=SqliteRuntime.Long(db,"SELECT count(*) FROM Observations");
            check(rows==count*3L+4,"Missing benchmark originals.");
            foreach(var sample in new[]{0,count/2,count-1})
            {
                var group=new[]{new ObservationId(f.Session.Id,CharacterInventoryProjector.Source,sample+3),
                    new ObservationId(f.Session.Id,CauseLogContracts.LogSource,sample+100),
                    new ObservationId(f.Session.Id,CauseLogContracts.FlowSource,sample+100)};
                foreach(var member in group)
                {
                    var commit=SqliteRuntime.Long(db,"SELECT commit_id FROM Observations WHERE stable_id=$id",("$id",member.ToString()));
                    var clock=System.Diagnostics.Stopwatch.StartNew();
                    var detail=await f.Reader.DetailAsync(commit);
                    clock.Stop();
                    var proof=detail.SavedCauses.Single();
                    check(proof.Quantity.Item.Id==group[0] && proof.Logs.Single().Item.Id==group[1] &&
                        proof.Classification.Item.Id==group[2],"Benchmark evidence crossed a saved receipt.");
                    if(!elapsed.TryGetValue(member.Source,out var list))elapsed[member.Source]=list=[];
                    list.Add(clock.Elapsed.TotalMilliseconds);
                }
            }
        }
        var statistics=new { Synthetic=true,Observations=rows,Classifications=count,ElapsedMs=elapsed,Plan=plan,
            Scope="First, middle and last records. No cache conditioning. Not game performance." };
        await File.WriteAllTextAsync(Path.Combine(root,"saved-causes-benchmark.json"),
            JsonSerializer.Serialize(statistics,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine(JsonSerializer.Serialize(elapsed));
    }
}
