using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class WalletBalanceScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9874);
    private static readonly LedgerDomain Wallet = new("character", Character.ContentId, 2000);
    private static readonly LedgerDomain Bag = new("character", Character.ContentId, 0);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private const StatisticsPeriod Day = StatisticsPeriod.Day;

    public static async Task RunAsync(string root, Action<bool,string> check)
    {
        var directory = Path.Combine(root, "wallet-balances");
        var path = Path.Combine(directory, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), Character);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var range = new HistoryRange(At.AddDays(1), At.AddDays(11));
        await using (var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline))
        {
            void Save(int day, long? after, bool currency = true, bool verified = true, long? before = null)
            {
                var update = new DomainUpdate(Wallet, before is null ? day + 1 : day, before is null, verified,
                    after is null ? [] : [new(Gil,"Unit proof",currency,before,after.Value)]);
                var result = writer.TryEnqueue(new(Character, new(session.Id,"wallet-balance",day+1), At.AddDays(day),day,
                    "offline","synthetic wallet history",[update,new(Bag,day+1,true,true,[new(Gil,"Other domain",true,null,98765)])],[]));
                if (result != AdmissionResult.Accepted) throw new InvalidOperationException("Wallet fixture admission rejected.");
            }
            Save(0,100);
            Save(1,120,before:100);
            Save(2,999,currency:false);
            Save(3,444);
            Save(4,0);
            Save(5,null);
            Save(6,40);
            Save(7,777,verified:false);
            Save(9,125);
            Save(11,222);
            await writer.FlushAsync();
        }
        // Deliberately incomplete metadata on this isolated, synthetic record only.
        using (var db = SqliteRuntime.Open(path,false))
            SqliteRuntime.Execute(db, "UPDATE Observations SET payload=json_remove(payload,'$.Updates[0].Values[0].IsCurrency') WHERE commit_id=4");

        var page = await reader.WalletBalancesAsync(range,Day,Utc);
        var points = page.Points;
        var generic = await reader.HistoricalBalancesAsync(range,Gil,Wallet,Day,Utc);
        var money = await reader.MoneyFlowAsync(range);
        var proof = new {Synthetic=true, money.LastBalance, money.ObservedNet, page.Fence,
            Samples = points.Select(p=>new {p.AsOfUtc,p.Commit,Status=p.Status.ToString(),p.IsCurrency,p.Quantity})};
        await File.WriteAllTextAsync(Path.Combine(directory,"proof.json"),JsonSerializer.Serialize(proof,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine(JsonSerializer.Serialize(proof));
        check(page.WalletOnly && !generic.WalletOnly && page.Asset==Gil && page.Domain==Wallet && page.Fence==10 &&
            page.Dataset==money.Dataset && page.Revision==money.Revision && page.Fence==money.Fence && page.Range==money.Range,
            "Wallet page did not use the exact body wallet at the dashboard snapshot.");
        check(points.Length==11 && points[0].AsOfUtc==range.FromUtc && points[^1].AsOfUtc==range.ToUtc &&
            points[0].Quantity==100 && points[^1].Quantity==125 && money.LastBalance==222,
            "Boundary samples included a later observation or leaked the last saved balance.");
        check(money.ObservedNet==20 && points[1].Quantity==120 && !points[1].IsBaseline,
            "A boundary comparison, another domain, or a baseline became earned money.");
        check(generic.Points[2].Quantity==999 && generic.Points[3].Quantity==444 && generic.Points[5].Quantity==0,
            "Wallet display rules leaked into the generic historical data.");
        check(points[2] is {Status:HistoricalBalanceStatus.DifferentUnit,Quantity:null,IsCurrency:false,Commit:3},
            "Item 1 was treated as gil.");
        check(points[3] is {Status:HistoricalBalanceStatus.UnprovenUnit,Quantity:null,IsCurrency:null,Commit:4},
            "Missing currency marker became a number or an item.");
        check(points[4] is {Status:HistoricalBalanceStatus.LastKnown,Quantity:0,IsCurrency:true,Commit:5},
            "A typed zero was lost.");
        check(points[5] is {Status:HistoricalBalanceStatus.UnprovenUnit,Quantity:null,IsBaseline:true,Commit:6},
            "An empty baseline became proof of zero currency.");
        check(points[6].Quantity==40 && points[7].Quantity is null && points[8].Quantity is null &&
            points[7].Status is HistoricalBalanceStatus.Unverified or HistoricalBalanceStatus.Gap && points[7].Status==points[8].Status &&
            points[9].Quantity==125 && points[10].Quantity==125, "Invalid quantity was carried through a gap, or a valid recovery was lost.");
        foreach (var point in points)
        {
            check(point.CanInspect && point.Commit<=page.Fence && point.ObservedAt<point.AsOfUtc, "Lost or future original.");
            check(point.Quantity is null || point.Status==HistoricalBalanceStatus.LastKnown && point.IsCurrency==true,
                "Balance amount leaked from an untyped or rejected record.");
        }
        var early = await reader.WalletBalancesAsync(range,Day,Utc,fence:3);
        check(early.Points.Skip(2).All(p=>p.Status==HistoricalBalanceStatus.DifferentUnit && p.Quantity is null && p.Commit==3),
            "An earlier currency value was carried past a noncurrency observation.");
        var empty = await reader.WalletBalancesAsync(range,Day,Utc,fence:0);
        check(empty.Points.All(p=>!p.CanInspect && p.Quantity is null && p.Status==HistoricalBalanceStatus.NeverObserved),
            "Zero-fence wallet leaked a record.");
        foreach (var period in Enum.GetValues<StatisticsPeriod>())
        {
            var zone = TimeZoneInfo.CreateCustomTimeZone("offline-09",TimeSpan.FromHours(9),"offline","offline");
            var shifted = await reader.WalletBalancesAsync(new(At.AddMinutes(10),At.AddDays(10).AddMinutes(5)),period,zone);
            check(shifted.Points[0].Quantity==100 && shifted.Points[^1].Quantity==125 && shifted.Period==period &&
                shifted.Points.All(x=>x.AsOfLocal.Offset==zone.BaseUtcOffset), "Calendar switch moved the selected boundaries.");
        }
        var broad = new HistoryRange(At.AddDays(-150),range.ToUtc);
        var newest = await reader.WalletBalancesAsync(broad,Day,Utc);
        var older = await reader.WalletBalancesAsync(broad,Day,Utc,newest.OlderWindowToUtc,newest.Fence,newest.Dataset,newest.Revision);
        check(newest.OlderWindowToUtc==older.WindowToUtc && older.OlderWindowToUtc is null &&
            newest.Points[0]==older.Points[^1] && older.Points.All(p=>p.Quantity is null), "Adjacent pages lost the shared seed.");
        var file = Path.Combine(directory,"full.csv");
        var count = await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader,older,file);
        var rows = MoneyHistoryScenarios.Csv(file).Skip(1).ToArray();
        check(count==162 && rows.Length==count && rows.All(r=>r.Length==16 && r[2]=="10") &&
            rows.Select(r=>r[7]).Distinct().Count()==count && rows[0][9]=="125" && rows[^1][10]=="NeverObserved",
            "Export from the older page did not cover the full unique range.");
        check(rows.Any(r=>r[9]=="0" && r[14]=="1") && rows.Any(r=>r[10]=="DifferentUnit" && r[9]=="" && r[14]=="0") &&
            rows.Any(r=>r[10]=="UnprovenUnit" && r[9]=="" && r[14]=="") && rows.All(r=>r[9]==""||r[14]=="1"),
            "CSV and chart did not agree on typed zero, noncurrency, or missing evidence.");
        var invalid = Path.Combine(directory,"rejected.csv");
        foreach (var wrong in new[]{page with {Domain=Bag},page with {Asset=new(AssetNamespace.Item,2)}})
        {
            try { await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader,wrong,invalid); check(false,"Wrong wallet admitted."); }
            catch (ArgumentException) { check(!File.Exists(invalid), "Wrong wallet published a file."); }
        }
        foreach (var wrong in new[]{page with {Dataset=Guid.NewGuid()},page with {Revision=Guid.NewGuid()}})
        {
            try { await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader,wrong,invalid); check(false,"Stale wallet admitted."); }
            catch (InvalidOperationException) { check(!File.Exists(invalid), "Stale wallet published a file."); }
        }
        try { await LedgerDataManagement.ExportHistoricalBalancesCsvAsync(reader,page,invalid,cancellationToken:new(true)); check(false,"Cancelled wallet export completed."); }
        catch(OperationCanceledException)
        {
            check(!File.Exists(invalid) && !Directory.EnumerateFiles(directory,"*.partial-*").Any(), "Cancelled export leaked data.");
        }
        await BrowserAsync(path,directory,broad,check);
    }

    private static async Task BrowserAsync(string path, string directory, HistoryRange range, Action<bool,string> check)
    {
        var browser = new LedgerBrowser(timeProvider:new Clock());
        try
        {
            var file=Path.Combine(directory,"browser.csv");
            check(!browser.TryLoadWalletBalances(browser.State,Day), "Unprepared dashboard admitted wallet navigation.");
            browser.Open(path,Character,LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(new(range),false); await browser.PendingOperation;
            var start=browser.State;
            check(start.Error is null && !browser.TryLoadWalletBalances(start with{},Day) &&
                !browser.TryLoadWalletBalances(start,(StatisticsPeriod)999) && !browser.TryCloseWalletBalances(start) &&
                !browser.TryExportHistoricalBalances(start,file,true), "Invalid frame, period or missing wallet admitted.");
            check(browser.TryLoadHistoricalBalances(start,Gil,Bag,Day), "Generic history rejected.");
            await browser.PendingOperation;
            var generic=browser.State.HistoricalBalances!;
            var original=generic.Points[^1];
            check(browser.TryOpenBalanceOriginal(browser.State,original), "Bag proof rejected.");
            await browser.PendingOperation;
            var bagProof=browser.State.BalanceOriginal;
            check(browser.TryLoadWalletBalances(browser.State,Day), "Prepared wallet selection rejected.");
            await browser.PendingOperation;
            var frame=browser.State;
            var page=frame.WalletBalances!;
            check(frame.Error is null && page is { WalletOnly:true, Fence:10 } && page.Points[^1].Quantity==125 &&
                frame.MoneyFlow?.LastBalance==222 && ReferenceEquals(frame.HistoricalBalances,generic) &&
                ReferenceEquals(frame.BalanceOriginal,bagProof), "Wallet replaced generic history.");
            var point=page!.Points[^1];
            check(!browser.TryOpenBalanceOriginal(frame,point) && !browser.TryOpenBalanceOriginal(frame,original,true) &&
                !browser.TryOpenBalanceOriginal(frame,point with{},true) && !browser.TryOpenBalanceOriginal(start,point,true) &&
                !browser.TryOpenBalanceOriginal(frame,page.Points[0],true), "A foreign, missing, stale or cloned point was accepted.");
            check(browser.TryOpenBalanceOriginal(frame,point,true), "Current endpoint rejected.");
            await browser.PendingOperation;
            var inspected=browser.State;
            check(inspected.WalletOriginal is {Commit:9,Fence:10,Detail.Original.Updates.Length:2} &&
                inspected.WalletOriginal.Detail.Original.Updates[0].Values[0].After==125 && ReferenceEquals(inspected.WalletBalances,page) &&
                ReferenceEquals(inspected.BalanceOriginal,bagProof), "Wrong end-of-window proof or collision with generic proof.");
            check(!browser.TryCloseBalanceOriginal(frame,true) && browser.TryCloseBalanceOriginal(inspected,true) &&
                browser.State.WalletOriginal is null && ReferenceEquals(browser.State.BalanceOriginal,bagProof), "Stale close altered independent evidence.");
            var other = page.Points.First(p=>p.Status==HistoricalBalanceStatus.DifferentUnit);
            check(browser.TryOpenBalanceOriginal(browser.State,other,true), "A noncurrency original was hidden.");
            await browser.PendingOperation;
            check(browser.State.WalletOriginal?.Detail?.Original?.Updates[0].Values[0].IsCurrency==false &&
                browser.TryNextHistoricalBalances(browser.State,wallet:true), "Missing item proof or older page.");
            await browser.PendingOperation;
            check(browser.State.WalletOriginal is null && browser.State.WalletBalances?.WindowToUtc==page.OlderWindowToUtc &&
                browser.State.WalletBalances?.WalletOnly==true && !browser.TryNextHistoricalBalances(browser.State,wallet:true) &&
                !browser.TryOpenBalanceOriginal(browser.State,point,true), "Paging leaked a stale original or changed the selection.");
            check(browser.TryExportHistoricalBalances(browser.State,file,true), "Browser export rejected.");
            await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.CsvProgress is null && MoneyHistoryScenarios.Csv(file).Length==163 &&
                ReferenceEquals(browser.State.BalanceOriginal,bagProof), "Wrong full browser CSV or discarded proof.");
            check(browser.TryNextHistoricalBalances(browser.State,first:true,wallet:true), "Return to first wallet page rejected.");
            await browser.PendingOperation;
            check(browser.State.WalletBalances?.Points[^1].Quantity==125 && !browser.TryOpenBalanceOriginal(browser.State,point,true) &&
                browser.TryLoadWalletBalances(browser.State,StatisticsPeriod.Week), "Fresh sampling accepted stale reference or rejected period switch.");
            await browser.PendingOperation;
            var weekly=browser.State;
            check(weekly.WalletBalances?.Period==StatisticsPeriod.Week && weekly.WalletBalances.Range==range &&
                weekly.WalletBalances.CalendarRules==page.CalendarRules && weekly.WalletBalances.Points[^1].Quantity==125 &&
                weekly.WalletBalances.Fence==page.Fence, "Changing calendar resolution changed the underlying snapshot.");
            check(!browser.TryCloseWalletBalances(frame) && browser.TryCloseWalletBalances(weekly) &&
                browser.State.WalletBalances is null && ReferenceEquals(browser.State.MoneyFlow,frame.MoneyFlow) &&
                ReferenceEquals(browser.State.HistoricalBalances,generic) && ReferenceEquals(browser.State.BalanceOriginal,bagProof),
                "Closing wallet replaced the dashboard or another view.");
            check(browser.TryLoadWalletBalances(browser.State,Day), "Wallet did not reopen."); await browser.PendingOperation;
            var previous=browser.State;
            var session = new LedgerSession(Guid.NewGuid(),Character);
            await using(var writer = await LedgerWorkspace.OpenAsync(path,session,LedgerPurpose.Offline))
            {
                check(writer.TryEnqueue(new(Character,new(session.Id,"new-wallet",1),At.AddDays(13),1,"offline","later",
                    [new(Wallet,44,true,true,[new(Gil,"Later",true,null,555)])],[]))==AdmissionResult.Accepted,"Late record rejected.");
                await writer.FlushAsync();
            }
            check(browser.TryLoadWalletBalances(previous,StatisticsPeriod.Month), "Month view rejected."); await browser.PendingOperation;
            var old=browser.State;
            check(old.WalletBalances?.Fence==10 && old.WalletBalances.Points[^1].Quantity==125 && old.MoneyFlow?.LastBalance==222,
                "Live append escaped the dashboard fence.");
            browser.Refresh(new(range),false); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Dashboard?.Fence==11 && browser.State.MoneyFlow?.LastBalance==555 &&
                browser.State.WalletBalances is null && browser.State.WalletOriginal is null &&
                !browser.TryLoadWalletBalances(old,Day) && !browser.TryCloseWalletBalances(old), "Refresh retained stale wallet selection.");
            await browser.StopAsync();
            check(!browser.TryLoadWalletBalances(browser.State,Day), "Stopped browser admitted wallet work.");
        }
        finally { await browser.StopAsync(); }
    }

    private sealed class Clock : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => Utc;
    }
}
