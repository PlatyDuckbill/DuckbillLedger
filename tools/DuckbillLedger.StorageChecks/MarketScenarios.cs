using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

/// <summary>Market purchases and sales through the real writer and readers. Synthetic values in an artifact ledger.</summary>
internal static class MarketScenarios
{
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Potion = new(AssetNamespace.Item, 4551);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "market", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder); var path = Path.Combine(folder, "ledger.db");
        await ArrivalAsync(Path.Combine(folder, "arrival", "ledger.db"), check);
        await KeeperAsync(Path.Combine(folder, "keeper", "ledger.db"), check);
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9961)); LedgerDomain Own(int container) => new("character", 9961, container); var place = MarketSales.Place(session.Character);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-10); long gil = 100_000, potions = 5, quantities = 0, logs = 0, sales = 0, flows = 1000; long Mono(int s) => (1000L + s) * frequency;
        CaptureEnvelope Quantity(int s, long change, long items = 0)
        {
            var first = ++quantities == 1; var (g, p) = (gil, potions); gil += change; potions += items; var domains = new List<DomainUpdate>(); var legs = new List<FlowLeg>();
            if (first || change != 0) { domains.Add(new(Own(2000), 1, first, true, [new(Gil, "Gil", true, first ? null : g, gil)])); if (!first) legs.Add(new(Own(2000), Gil, "Gil", true, FlowKind.Unknown, Math.Abs(change), Confidence.Unclassified, true, "synthetic unknown", change < 0)); }
            if (first || items != 0) { domains.Add(new(Own(0), 1, first, true, [new(Potion, "Potion", false, first ? null : p, potions)])); if (!first) legs.Add(new(Own(0), Potion, "Potion", false, FlowKind.Unknown, Math.Abs(items), Confidence.Unclassified, true, "synthetic unknown", items < 0)); }
            return new(session.Character, new(session.Id, CharacterInventoryProjector.Source, quantities), start.AddSeconds(s), Mono(s), "offline-market/v1", "synthetic", [.. domains], [.. legs]);
        }
        CauseLog Bought(int s, uint id, long quantity, long price) => new(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), id, CauseActor.Unknown, Potion, quantity, price, start.AddSeconds(s), Mono(s));
        CaptureEnvelope Original(CauseLog log) => new(session.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
        ObservationId Next() => new(session.Id, MarketSales.Source, ++sales);

        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        void Save(CaptureEnvelope value) => check(writer.TryEnqueue(value) == AdmissionResult.Accepted, "A synthetic record was refused: " + value.ContractVersion);
        var matcher = new CharacterCauseMatcher(frequency); matcher.Begin(session); var made = new List<CaptureEnvelope>(); Save(Quantity(0, 0));
        // Three bought into the bag, one that went elsewhere, and gil whose price does not fit.
        foreach (var (s, id, count, bag, price, told) in new[] { (10, 734u, 3L, 3L, 2100L, 2100L), (20, 735u, 1L, 0L, 800L, 800L), (30, 735u, 1L, 0L, 500L, 499L) })
        {
            var quantity = Quantity(s, -price, bag); var log = Bought(s, id, count, told); Save(Original(log)); Save(quantity); matcher.AddLog(log); matcher.AddQuantity(quantity);
            foreach (var match in matcher.Advance(Mono(s + 3))) { made.Add(match); Save(match); }
        }
        var sold = MarketSales.Build(new MarketSale(MarketSales.Several, 3, Potion, 5, 1000, 4750), session.Character, Next(), start.AddSeconds(40), Mono(40)); Save(sold);
        var away = MarketSales.Build(new MarketAbsence(1900, 2, start), session.Character, Next(), start.AddSeconds(50), Mono(50)); Save(away);
        // The same gil is taken from the retainer afterwards.
        var taken = Quantity(60, 6650); var move = new RetainerGilMove(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), 0xa1, gil - 6650, gil, 7000, 350, taken.ObservedAt, taken.MonotonicTicks);
        Save(move.Original(session.Character)); Save(taken); Save(move.Build(taken, new(session.Id, CauseLogContracts.FlowSource, ++flows))); await writer.FlushAsync();
        check(made.Count == 2 && made.All(value => Verified(path, value) == value.Flows.Length) && Verified(path, sold) == 2 && Verified(path, away) == 1, "A purchase or sale was not accepted: " + made.Count);

        var reader = new LedgerReader(path, session.Character, LedgerPurpose.Character); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(5)); var money = await reader.MoneyFlowAsync(range);
        MoneySourceRow? Of(FlowCause cause) => money.Sources.FirstOrDefault(row => row.Cause == cause);
        check(money.Income(true) == 6650 && money.Income(false) == 0 && money.Expense(true) == 2900 && Of(FlowCause.MarketPurchase)?.EstimatedExpense == 2900 && Of(FlowCause.MarketSale)?.EstimatedIncome == 4750 && Of(FlowCause.MarketSaleAway)?.EstimatedIncome == 1900,
            $"The market has other totals: {money.Income(true)}/{money.Expense(true)}");
        check(money is { MovedIn: 6650, MovedOut: 0, PaidToRetainers: 6650, UnresolvedOut: 500, UnresolvedIn: 0, ObservedNet: 3250 } && money.LastBalance == gil, $"Gil from the retainer counts twice, or the wallet changed: {money}");
        check(money.UnexplainedNet(true) == -500 && money.UnexplainedNet(false) == 3250 - 6650, $"The difference counts sales: {money.UnexplainedNet(true)}/{money.UnexplainedNet(false)}");
        var trend = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(trend.Points.Sum(p => p.Amounts.Income(true)) == 6650 && trend.Points.Sum(p => p.Amounts.Expense(true)) == 2900 && trend.Points.Sum(p => p.PaidToRetainers) == 6650 && trend.Points.Sum(p => p.Difference(true) ?? 0) == -500 &&
            trend.Points.Sum(p => p.MovedIn) == 6650 && trend.Sources.Select(row => row.Cause).ToHashSet().SetEquals([FlowCause.MarketPurchase, FlowCause.MarketSale, FlowCause.MarketSaleAway]), "The chart has other totals than the summary.");

        // The balance with the retainers: 0 at first, 4,750 and 1,900 from sales, and 6,650 taken back. Only the last amount, 350, is known.
        var long1 = new HistoryRange(start.AddDays(-2), start.AddDays(3)); var page = await reader.WalletBalancesAsync(long1, StatisticsPeriod.Day, TimeZoneInfo.Utc); var trail = page.Trail!; var days = page.Points.Length;
        check(trail.Since == start.AddSeconds(40) && trail.After.Length == days && trail.After[0] == new RetainerGilAfter(-6650, 6650) && trail.After[^1] == default, "The gil of the retainers is not followed back: " + trail.Since);
        var both = page.WithRetainers(350, 0, start.AddHours(1))!; check(both.Points[^1].Quantity == gil + 350 && both.Points[0].Quantity is null && both.Points.Zip(page.Points).All(pair => pair.First.Quantity is null == (pair.Second.Quantity is null || pair.Second.AsOfUtc <= trail.Since)) && both.MatchesWallet(await reader.MoneyFlowAsync(long1, page.Fence), session.Character), "The balance with the retainers is wrong.");
        check((await reader.WalletBalancesAsync(long1, StatisticsPeriod.Day, TimeZoneInfo.Utc, fence: 1)).Trail is { Since: null } none && none.After.All(part => part == default), "Later records are in an older balance.");

        var all = await reader.ActivitiesAsync(new(range)); var sale = all.Items.Single(row => row.Cause == FlowCause.MarketSale);
        // Gil in and an item out have no common direction, as in a shop. The notification with the wrong price stays a row of its own.
        check(all.Items.Length == 8 && sale is { FlowKind: null, Confidence: Confidence.Estimated, HasGap: false } && sale.Amounts.Single(a => a.Asset == Gil).Change == 4750 && sale.Amounts.Single(a => a.Asset == Potion).Change == -5, "A sale is not one row: " + string.Join(" | ", all.Items));
        foreach (var (income, count) in new[] { (true, 2), (false, 2) }) { var list = await reader.ActivitiesAsync(money.History(income)); check(list.Items.Length == count, $"The income or expense list has other rows: {income} {list.Items.Length}"); }
        foreach (var (cause, count) in new[] { (FlowCause.MarketPurchase, 2), (FlowCause.MarketSale, 1), (FlowCause.MarketSaleAway, 1) })
        {
            var chosen = await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = cause }); check(chosen.Items.Length == count, "The source cannot be chosen: " + cause);
            var filter = money.History(cause); var rows = await reader.ActivitiesAsync(filter); check(rows.Items.Length == count, $"The list of a source differs from its total: {cause} {rows.Items.Length}");
        }
        var detail = await reader.ActivityDetailAsync(sale.RootCommit, all.Fence, all.Dataset, all.Revision); check(MarketSales.ReadSale(detail.Records.Single().Original) is { Listed: 1000, Received: 4750, Town: 3 }, "The evidence of a sale cannot be read back.");
        var dashboard = await reader.DashboardAsync(new(range)); check(dashboard.Holdings.All(h => h.Domain != place) && dashboard.Coverage.All(c => c.Domain != place), "The market became a place with a balance.");

        // Changed, moved or confirmed sales never count.
        var forged = new (string Name, CaptureEnvelope Value)[]
        {
            ("other amount", sold with { Id = Next(), Flows = [sold.Flows[0] with { Quantity = 9999 }, sold.Flows[1]] }), ("confirmed", sold with { Id = Next(), Flows = [sold.Flows[0] with { Confidence = Confidence.Confirmed }, sold.Flows[1]] }),
            ("in the wallet", sold with { Id = Next(), Flows = [sold.Flows[0] with { Domain = Own(2000) }, sold.Flows[1]] }), ("other source", away with { Id = Next(), Flows = [away.Flows[0] with { Cause = FlowCause.DutyGil }] }),
            ("no evidence", away with { Id = Next(), Evidence = "none" }), ("impossible evidence", away with { Id = Next(), Evidence = JsonSerializer.Serialize(new MarketAbsence(1900, 0, start)) }),
        };
        foreach (var (_, value) in forged) Save(value);
        var bought = made[0]; Save(bought with { Id = new(session.Id, CauseLogContracts.FlowSource, ++flows) }); Save(sold); await writer.FlushAsync(); var after = await reader.MoneyFlowAsync(range);
        foreach (var (name, value) in forged) check(Verified(path, value) == 0, "A forged sale was accepted: " + name);
        check(after.Income(true) == 6650 && after.Expense(true) == 2900, $"A forged or repeated record counted: {after.Income(true)}/{after.Expense(true)}");
        var browser = new LedgerBrowser(); browser.Open(path, session.Character, LedgerPurpose.Character); await browser.PendingOperation; check(browser.State is { Error: null, MoneyFlow: not null }, "The browser cannot show the market: " + browser.State.Error);
    }

    /// <summary>As in the user's first purchase: the gil leaves, and the item arrives in the next record.</summary>
    private static async Task ArrivalAsync(string path, Action<bool, string> check)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9962)); LedgerDomain Own(int container) => new("character", 9962, container);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-10); long sequence = 0, logs = 0; long Mono(double s) => (long)((1000 + s) * frequency); var hq = Potion with { }; hq = new(AssetNamespace.Item, 4551, true);
        CaptureEnvelope Record(double s, bool first, params (int Container, AssetKey Asset, long Before, long After)[] rows) => new(session.Character, new(session.Id, CharacterInventoryProjector.Source, ++sequence), start.AddSeconds(s), Mono(s), "offline-market/v1", "synthetic",
            [.. rows.Select(r => new DomainUpdate(Own(r.Container), 1, first, true, [new(r.Asset, "x", r.Asset == Gil, first ? null : r.Before, r.After)]))], first ? [] : [.. rows.Select(r => new FlowLeg(Own(r.Container), r.Asset, "x", r.Asset == Gil, FlowKind.Unknown, Math.Abs(r.After - r.Before), Confidence.Unclassified, true, "synthetic unknown", r.After < r.Before))]);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character); var matcher = new CharacterCauseMatcher(frequency); matcher.Begin(session);
        void Save(CaptureEnvelope value) => check(writer.TryEnqueue(value) == AdmissionResult.Accepted, "A synthetic record was refused."); long gil = 9000, held = 0;
        void Take(CaptureEnvelope value) { Save(value); matcher.AddQuantity(value); }
        void Buy(double s, long count, long price)
        {
            var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), 734, CauseActor.Unknown, hq, count, price, start.AddSeconds(s), Mono(s)); Save(new(session.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], [])); matcher.AddLog(log);
            Take(Record(s, false, (2000, Gil, gil, gil -= price)));
        }
        void Arrive(double s, long count) => Take(Record(s, false, (0, hq, held, held += count)));
        void Settle(double s) { foreach (var match in matcher.Advance(Mono(s))) Save(match); }
        Save(Record(0, true, (2000, Gil, 0, 9000), (0, hq, 0, 0)));
        Buy(10, 1, 210); Arrive(10.3, 1); Settle(15);      // hidden: the same item and number at once
        Buy(20, 2, 300); Arrive(20.3, 1); Settle(25);      // another number
        Buy(30, 1, 210); Arrive(31.5, 1); Settle(36);      // too late
        Buy(40, 1, 210); Arrive(40.3, 1); Arrive(40.6, 1); Settle(45); // two arrivals, only one was bought
        Arrive(50, 1); Settle(55);                          // no purchase
        await writer.FlushAsync(); var reader = new LedgerReader(path, session.Character, LedgerPurpose.Character); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(5));
        foreach (var size in new[] { 200, 1 })
        {
            var rows = new List<LedgerActivity>(); HistoryCursor? next = null; do { var page = await reader.ActivitiesAsync(new(range), size, next); rows.AddRange(page.Items); next = page.Next; } while (next is not null);
            var bought = rows.Where(row => row.Cause == FlowCause.MarketPurchase).ToArray();
            check(bought.Length == 4 && bought.All(row => row.Bought is { } item && item.Asset == hq && row.Amounts.All(amount => amount.Asset == Gil)) && bought.Select(row => row.Bought!.Change).SequenceEqual([1L, 1L, 2L, 1L]), "A purchase does not name its item: " + size);
            var arrived = rows.Where(row => row.BoughtArrival).ToArray(); check(arrived.Length == 1 && arrived[0].ObservedAt == start.AddSeconds(10.3) && arrived[0].Amounts.Single().Change == 1 && rows.Count == 11, $"Another record was taken for the bought item: {size} {arrived.Length}/{rows.Count}");
        }
        var item = await reader.ActivitiesAsync(new HistoryFilter(range) { ItemId = 4551 }); check(item.Items.Count(row => row.BoughtArrival) == 1, "The history of the item lost its arrival.");
    }

    /// <summary>Notified gil and moves survive a restart, files of older versions stay readable, and nothing is lost while the file is read.</summary>
    private static async Task KeeperAsync(string path, Action<bool, string> check)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); var at = DateTimeOffset.UtcNow; MarketAbsence? sale = null;
        void See(RetainerKeeper keeper, long gil, int selling) { for (var i = 0; i < 2; i++) sale = keeper.Observe(path, new([new(1, "R", gil, true, selling)], null), at) ?? sale; }
        var keeper = new RetainerKeeper(); keeper.Open(path); await keeper.Pending; See(keeper, 1000, 5); keeper.Told(path, 300); keeper.Move(path, 1, 200); await keeper.Pending;
        check(sale is null && RetainerBookFile.Read(path).Sales is { Notified: 300, Notifications: 1 } saved && saved.Seen.Single() is { Gil: 1000, Selling: 5, Moved: 200 }, "What the market still expects was not saved.");
        var next = new RetainerKeeper(); next.Open(path); next.Move(path, 1, 100); await next.Pending; See(next, 2000, 3); await next.Pending;
        check(sale is { Received: 400, Sold: 1 } && RetainerBookFile.Read(path).Sales is { Notified: 0, Notifications: 0 }, "A restart, or a move while the file was read, changed a sale: " + sale);
        File.WriteAllText(RetainerBookFile.PathFor(path), "{\"Version\":1,\"Retainers\":[{\"Id\":\"1\",\"Name\":\"R\",\"Gil\":5,\"GilAt\":\"2026-12-30T00:00:00+00:00\",\"ItemsAt\":null,\"Items\":[]}]}");
        sale = null; var old = new RetainerKeeper(); old.Open(path); await old.Pending; check(old.Current is { Book: { Gil: 5, Sales.Seen.IsEmpty: true } }, "A file of the version before cannot be read."); See(old, 900, 1); check(sale is null, "The first list after an update was a sale.");
    }

    private static long Verified(string path, CaptureEnvelope value)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT coalesce(sum(f.verified),0) FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id WHERE o.stable_id=$id"; cmd.Parameters.AddWithValue("$id", value.Id.ToString()); return (long)cmd.ExecuteScalar()!;
    }
}
