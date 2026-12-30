using System.Diagnostics;
using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyQuantityUnitScenarios
{
    public static async Task RunAsync(string root,Action<bool,string> check)
    {
        var checks=0;
        void Verify(bool ok,string message){check(ok,message);checks++;}
        await using var f=await Fixture.OpenAsync(Path.Combine(root,"money-quantity-units"));
        await f.SaveAsync(true,null,1000,emptyPrefix:true);
        await f.SaveAsync(true,1000,1010);
        var noncurrency=await f.SaveAsync(false,1010,10010);
        var early=await f.Reader.MoneyFlowAsync(f.Range);
        Verify(early.ObservedNet==10 && early.BaselineValues==1 && early.UnprovenQuantityValues==0,
            "Explicit noncurrency quantity became gil or broke empty-prefix ordinal mapping.");
        Verify(early.LastBalance is null && early.Sources.IsEmpty && early.Income(true)==0,"Noncurrency current value became a money balance/income.");
        var earlyTrend=await f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc);
        Verify(earlyTrend.Points.Sum(p=>p.ObservedNet)==10 && earlyTrend.Points.Sum(p=>p.ComparedValues)==1 &&
            earlyTrend.Points.Sum(p=>p.BaselineValues)==1,"Trend counted explicit noncurrency or lost true baseline.");
        var nonRange=new HistoryRange(noncurrency.ObservedAt,noncurrency.ObservedAt.AddTicks(1));
        var nonSummary=await f.Reader.MoneyFlowAsync(nonRange);
        Verify(nonSummary.ObservedNet is null && nonSummary.BaselineValues==0 && nonSummary.UnprovenQuantityValues==0,
            "Only known noncurrency records invented observed zero gil.");
        Verify(!(await f.Reader.MoneyTrendAsync(nonRange,StatisticsPeriod.Day,TimeZoneInfo.Utc)).Points.Single().HasEvidence,
            "Known noncurrency row became a money evidence marker.");
        Verify((await f.Reader.HistoryAsync(nonSummary.History())).Items.IsEmpty &&
            (await f.Reader.ActivitiesAsync(nonSummary.History())).Items.IsEmpty &&
            (await f.Reader.DashboardAsync(nonSummary.History())).Holdings.IsEmpty,
            "Wallet history included a noncurrency quantity/holding with the gil ID.");
        await f.SaveAsync(true,null,2000);
        await f.SaveAsync(true,2000,1980);
        await f.SaveAsync(false,1980,2980,verified:false);
        await f.SaveAsync(true,1980,1985,verified:false);
        await f.SaveAsync(true,null,3000);
        await f.SaveAsync(false,null,9000);
        await f.SaveAsync(true,null,3000);
        var missing=await f.SaveAsync(true,3000,3007); ChangeUnit(f,missing,null);
        var number=await f.SaveAsync(true,3007,3018); ChangeUnit(f,number,"1");
        var text=await f.SaveAsync(true,3018,3031); ChangeUnit(f,text,"\"true\"");
        await f.SaveAsync(true,3031,3033,emptyPrefix:true);
        var all=await f.Reader.MoneyFlowAsync(f.Range);
        var chart=await f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc);
        Verify(all.ObservedNet==-8 && all.BaselineValues==4 && all.UnappliedValues==1,
            "Money quantities mixed unit flags, baseline resets, failed values or empty update ordinals.");
        Verify(all.UnprovenQuantityValues==3 && all.UnexplainedNet(true)==-8,"Missing/numeric/string units were treated as proven currency.");
        Verify(chart.Points.Sum(p=>p.ObservedNet)==-8 && chart.Points.Sum(p=>p.ComparedValues)==3 &&
            chart.Points.Sum(p=>p.BaselineValues)==4 && chart.Points.Sum(p=>p.UnappliedValues)==1 &&
            chart.Points.Sum(p=>p.UnprovenQuantityValues)==3,"Summary/trend diverged on original unit proof.");
        Verify(all.LastBalance==3033 && all.BalanceCoverage==DomainCoverage.LastKnown,"Historical-unit proof relabelled current saved balance.");
        var walletRaw = await f.Reader.HistoryAsync(all.History());
        var walletGrouped = await f.Reader.ActivitiesAsync(all.History());
        Verify(walletRaw.Items.Length == 12 && walletRaw.Items.All(row => row.Id != noncurrency.Id) &&
            walletRaw.Items.Select(row => row.Commit).SequenceEqual(walletGrouped.Items.Select(row => row.RootCommit)),
            "Money history lost gap evidence or included positive noncurrency quantities.");
        Verify((await f.Reader.DashboardAsync(all.History())).UnverifiedUpdates == 1,
            "Wallet history counted a failed noncurrency quantity as unapplied gil.");
        var walletStats = await f.Reader.QuantityStatisticsAsync(all.History(), StatisticsPeriod.Day, TimeZoneInfo.Utc);
        Verify(walletStats.Rows is [{ ObservedNet: -8, BaselineValues: 4, ComparedValues: 3, MissingLabels: 3, UnappliedValues: 1 }] &&
            walletStats.Rows[0].GapRecords == all.GapRecords, "Wallet history statistics disagreed with the proven units, gaps or missing-unit count.");
        var frozen=await f.Reader.MoneyFlowAsync(f.Range,early.Fence,early.Dataset,early.Revision);
        Verify(frozen.ObservedNet==10 && frozen.UnprovenQuantityValues==0 && frozen.LastBalance is null,
            "Frozen money used future metadata/counts or mutable balance.");
        var frozenChart=await f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc,fence:early.Fence);
        Verify(frozenChart.Points.SequenceEqual(earlyTrend.Points),"Frozen chart changed after later unit records.");
        var missingRange=new HistoryRange(missing.ObservedAt,missing.ObservedAt.AddTicks(1));
        var missingSummary=await f.Reader.MoneyFlowAsync(missingRange);
        var missingPoint=(await f.Reader.MoneyTrendAsync(missingRange,StatisticsPeriod.Day,TimeZoneInfo.Utc)).Points.Single();
        Verify(missingSummary.ObservedNet is null && missingSummary.UnprovenQuantityValues==1 && missingSummary.BaselineValues==0,
            "Only unknown-unit record became known zero/comparison.");
        Verify(missingPoint.HasEvidence && missingPoint.ObservedNet is null && missingPoint.ComparedValues==0 &&
            missingPoint.UnprovenQuantityValues==1 && missingPoint.GapRecords==0,"Unknown-unit-only point lost evidence or invented a gap/net.");
        Verify((await f.Reader.HistoryAsync(missingSummary.History())).Items.Single().Id == missing.Id &&
            (await f.Reader.ActivitiesAsync(missingSummary.History())).Items.Single().Amounts.Single().IsCurrency is null,
            "An unknown-unit-only interval stopped opening the original quantity.");
        Verify((await f.Reader.QuantityStatisticsAsync(missingSummary.History(), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows
            is [{ ObservedNet: null, MissingLabels: 1, ComparedValues: 0, IsCurrency: null }], "Unknown unit became a proven amount in wallet statistics.");
        var raw=await f.Reader.HistoryAsync(new(f.Range));
        var detail=await f.Reader.DetailAsync(raw.Items.Single(r=>r.Id==noncurrency.Id).Commit);
        Verify(detail.Original!.Updates.Single().Values.Single().IsCurrency==false,"Read path rewrote original noncurrency flag.");
        Verify(raw.Items.Length==14,"Unit exclusion deleted original history records.");
        var grouped=await f.Reader.ActivitiesAsync(new(f.Range));
        Verify(grouped.Items.Length==raw.Items.Length,"Financial unit guard removed grouped originals.");
        var csv=Path.Combine(f.Folder,"all-originals.csv");
        await LedgerDataManagement.ExportActivitiesCsvAsync(f.Reader,new(f.Range),grouped,csv);
        using(var parser=new Microsoft.VisualBasic.FileIO.TextFieldParser(csv))
        {
            parser.SetDelimiters(",");parser.HasFieldsEnclosedInQuotes=true;parser.ReadFields();var roots=new HashSet<long>();
            while(!parser.EndOfData){var fields=parser.ReadFields()!;roots.Add(long.Parse(fields[3]));}
            Verify(roots.SetEquals(grouped.Items.Select(row=>row.RootCommit)),"All-originals CSV lost excluded-unit rows.");
        }
        using(var db=SqliteRuntime.Open(f.Path,false))
            SqliteRuntime.Execute(db,"UPDATE Holdings SET currency=0,name='synthetic current label changed' WHERE domain=$d AND asset=$a",
                ("$d",f.Wallet.ToString()),("$a",LedgerKeys.Asset(f.Gil)));
        var relabelled=await f.Reader.MoneyFlowAsync(f.Range);
        Verify(relabelled.ObservedNet==all.ObservedNet && relabelled.UnprovenQuantityValues==3 && relabelled.LastBalance is null,
            "Historical unit proof fell back to current Holdings metadata.");
        var stats=await f.Reader.QuantityStatisticsAsync(new(f.Range,1,f.Wallet.ToString()),StatisticsPeriod.Day,TimeZoneInfo.Utc);
        Verify(stats.Rows.Single().IsCurrency is null && stats.Rows.Single().MissingLabels==3,
            "Generic quantity statistics lost mixed/unknown original metadata semantics.");
        await Reject(()=>f.Reader.MoneyFlowAsync(f.Range,all.Fence+1),"Future money fence accepted.");
        await Reject(()=>f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc,fence:all.Fence+1),"Future chart fence accepted.");
        await Reject(()=>f.Reader.MoneyFlowAsync(f.Range,-1),"Negative money fence accepted.");
        var zeroFence=await f.Reader.MoneyFlowAsync(f.Range,0);
        Verify(zeroFence.ObservedNet is null && zeroFence.UnprovenQuantityValues==0 && zeroFence.BaselineValues==0,
            "Zero saved fence leaked later quantity metadata.");
        var beforeHashes=OriginalHashes(f.Path);
        using(var db=SqliteRuntime.Open(f.Path,false))
        {SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_cause_parent");SqliteRuntime.Execute(db,"DROP INDEX IF EXISTS ix_cause_log");}
        var legacy=await f.Reader.MoneyFlowAsync(f.Range);
        var legacyChart=await f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc);
        Verify(legacy.ObservedNet==all.ObservedNet && legacy.UnprovenQuantityValues==3 && legacyChart.Points.SequenceEqual(chart.Points),
            "Optional index absence changed money unit proof.");
        Verify(OriginalHashes(f.Path)==beforeHashes,"Read-only unit projection rewrote original payload/hash.");
        await using var noPayload=await Fixture.OpenAsync(Path.Combine(root,"money-unit-no-payload"));
        await noPayload.SaveAsync(true,null,10);
        var hidden=await noPayload.SaveAsync(true,10,11);
        using(var db=SqliteRuntime.Open(noPayload.Path,false))SqliteRuntime.Execute(db,"UPDATE Observations SET payload=NULL WHERE stable_id=$id",("$id",hidden.Id.ToString()));
        var hiddenRange=new HistoryRange(hidden.ObservedAt,hidden.ObservedAt.AddTicks(1));
        var unknown=await noPayload.Reader.MoneyFlowAsync(hiddenRange);
        Verify(unknown.ObservedNet is null && unknown.UnprovenQuantityValues==1,"Missing original payload borrowed mutable currency flag.");
        var unknownPoint=(await noPayload.Reader.MoneyTrendAsync(hiddenRange,StatisticsPeriod.Day,TimeZoneInfo.Utc)).Points.Single();
        Verify(unknownPoint.HasEvidence && unknownPoint.ObservedNet is null && unknownPoint.UnprovenQuantityValues==1,
            "Missing payload point became zero or disappeared.");
        Verify((await noPayload.Reader.HistoryAsync(unknown.History())).Items.Single().Id == hidden.Id &&
            (await noPayload.Reader.ActivitiesAsync(unknown.History())).Items.Length == 1, "Missing payload became unreachable.");
        await using var knownZero=await Fixture.OpenAsync(Path.Combine(root,"money-unit-zero"));
        await knownZero.SaveAsync(true,null,0);var unchanged=await knownZero.SaveAsync(true,0,0);
        var zeroRange=new HistoryRange(unchanged.ObservedAt,unchanged.ObservedAt.AddTicks(1));
        Verify((await knownZero.Reader.MoneyFlowAsync(zeroRange)).ObservedNet==0,
            "Known applied zero delta became unknown when filtering currency units.");
        Verify((await knownZero.Reader.MoneyTrendAsync(zeroRange,StatisticsPeriod.Day,TimeZoneInfo.Utc)).Points.Single() is {ObservedNet:0,ComparedValues:1,UnprovenQuantityValues:0},
            "Known zero chart comparison lost observed-zero semantics.");
        await File.WriteAllTextAsync(Path.Combine(f.Folder,"summary.json"),JsonSerializer.Serialize(new{Synthetic=true,Checks=checks,Early=early,After=all,
            Scope="Artifact-only SQLite original-unit/ordinal/fence/history/CSV projections;no userDB or game."},new JsonSerializerOptions{WriteIndented=true}));
        async Task Reject(Func<Task> action,string message){try{await action();Verify(false,message);}catch(ArgumentException){Verify(true,message);}}
    }

    private static void ChangeUnit(Fixture f,CaptureEnvelope envelope,string? jsonUnit)
    {
        using var db=SqliteRuntime.Open(f.Path,false);
        var payload=SqliteRuntime.String(db,"SELECT payload FROM Observations WHERE stable_id=$id",("$id",envelope.Id.ToString()));
        var patched=jsonUnit is null ? SqliteRuntime.String(db,"SELECT json_remove($p,'$.Updates[0].Values[0].IsCurrency')",("$p",payload)) :
            SqliteRuntime.String(db,"SELECT json_set($p,'$.Updates[0].Values[0].IsCurrency',json($unit))",("$p",payload),("$unit",jsonUnit));
        SqliteRuntime.Execute(db,"UPDATE Observations SET payload=$p,hash=$h WHERE stable_id=$id",("$p",patched),
            ("$h",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(patched)))),("$id",envelope.Id.ToString()));
    }
    private static string OriginalHashes(string path)
    {using var db=SqliteRuntime.Open(path,true);return SqliteRuntime.String(db,"SELECT group_concat(hash,'|') FROM (SELECT hash FROM Observations ORDER BY commit_id)");}

    public static async Task ReproduceAsync(string root)
    {
        await using var f = await Fixture.OpenAsync(Path.Combine(root,"money-unit-proof"));
        await f.SaveAsync(true,null,1000);
        await f.SaveAsync(true,1000,1010);
        await f.SaveAsync(false,1010,10010);
        var money = await f.Reader.MoneyFlowAsync(f.Range);
        var trend = await f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc);
        var futureFence = money.Fence+100;
        bool futureAccepted;
        try { await f.Reader.MoneyFlowAsync(f.Range,futureFence); futureAccepted=true; }
        catch(ArgumentException) { futureAccepted=false; }
        Console.WriteLine(JsonSerializer.Serialize(new { Synthetic=true,ExpectedObservedNet=10,ActualObservedNet=money.ObservedNet,
            TrendObservedNet=trend.Points.Sum(p=>p.ObservedNet),money.LastBalance,FutureFenceAccepted=futureAccepted,
            Scope="Artifact-only valid currency and explicit noncurrency Item1 records in body wallet;no userDB/game." },new JsonSerializerOptions{WriteIndented=true}));
    }

    public static async Task BenchmarkAsync(string root,int count,Action<bool,string> check)
    {
        if(count is < 1000 or >100000) throw new ArgumentOutOfRangeException(nameof(count));
        await using var f = await Fixture.OpenAsync(Path.Combine(root,"money-unit-benchmark"));
        long balance=1000;
        await f.SaveAsync(true,null,balance);
        for(var i=0;i<count;i++)
        {
            f.Enqueue(true,balance,++balance);
            if(i%1000==999) await f.Writer.FlushAsync();
        }
        await f.Writer.FlushAsync();
        var timer=Stopwatch.StartNew(); var money=await f.Reader.MoneyFlowAsync(f.Range); var summaryMs=timer.Elapsed.TotalMilliseconds;
        timer.Restart(); var trend=await f.Reader.MoneyTrendAsync(f.Range,StatisticsPeriod.Day,TimeZoneInfo.Utc,
            fence:money.Fence,dataset:money.Dataset,revision:money.Revision);var trendMs=timer.Elapsed.TotalMilliseconds;
        check(money.ObservedNet==count && money.BaselineValues==1 && trend.Points.Sum(p=>p.ObservedNet)==count &&
            trend.Points.Sum(p=>p.ComparedValues)==count,"Money quantity benchmark lost unit-verified quantities.");
        var result=new {Synthetic=true,Count=count,SummaryMs=summaryMs,TrendMs=trendMs,Scope="One uncontrolled-cache synthetic quantity read;not game/performance superiority proof."};
        await File.WriteAllTextAsync(Path.Combine(f.Folder,"timing.json"),JsonSerializer.Serialize(result,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine(JsonSerializer.Serialize(result));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Folder {get;}
        public CharacterKey Character {get;}=new(GameRegion.Korea,0xfffffffffffffff0);
        public LedgerSession Session {get;}
        public LedgerDomain Wallet {get;}
        public AssetKey Gil {get;}=new(AssetNamespace.Item,1);
        public LedgerWorkspace Writer {get;private set;}=null!;
        public LedgerReader Reader {get;private set;}=null!;
        public string Path {get;}
        public HistoryRange Range {get;}=new(DateTimeOffset.Parse("2026-01-01T00:00:00Z"),DateTimeOffset.Parse("2026-01-03T00:00:00Z"));
        private long sequence;
        private Fixture(string folder)
        {Folder=folder;Directory.CreateDirectory(folder);Path=System.IO.Path.Combine(folder,"ledger.db");Session=new(Guid.NewGuid(),Character);Wallet=new("character",Character.ContentId,2000);}
        public static async Task<Fixture> OpenAsync(string folder)
        {var f=new Fixture(folder);f.Writer=await LedgerWorkspace.OpenAsync(f.Path,f.Session,LedgerPurpose.Offline);f.Reader=new(f.Path,f.Character,LedgerPurpose.Offline);return f;}
        public CaptureEnvelope Enqueue(bool currency,long? before,long after,bool verified=true,bool emptyPrefix=false)
        {
            var stamp=++sequence;
            var quantity=new DomainUpdate(Wallet,1,before is null,verified,[new(Gil,"Synthetic quantity",currency,before,after)]);
            var envelope=new CaptureEnvelope(Character,new(Session.Id,"offline-money-unit",stamp),Range.FromUtc.AddHours(1).AddTicks(stamp),stamp,
                "offline","synthetic quantity-unit proof",emptyPrefix ? [new(new("character",Character.ContentId,0),1,true,true,[]),quantity] : [quantity],[]);
            if(Writer.TryEnqueue(envelope)!=AdmissionResult.Accepted) throw new InvalidOperationException("Unit fixture admission rejected.");
            return envelope;
        }
        public async Task<CaptureEnvelope> SaveAsync(bool currency,long? before,long after,bool verified=true,bool emptyPrefix=false)
        {var envelope=Enqueue(currency,before,after,verified:verified,emptyPrefix:emptyPrefix);await Writer.FlushAsync();return envelope;}
        public ValueTask DisposeAsync()=>Writer.DisposeAsync();
    }
}
