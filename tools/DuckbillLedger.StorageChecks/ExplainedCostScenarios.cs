using System.Collections.Immutable;
using System.Diagnostics;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.Data.Sqlite;

/// <summary>Teleport and repair costs and market listings through the real pipeline, writer and readers. Synthetic values in an artifact ledger.</summary>
internal static class ExplainedCostScenarios
{
    private const ulong Owner = 9961;
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Potion = new(AssetNamespace.Item, 4551, true), Sword = new(AssetNamespace.Item, 1601);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "explained-costs", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder); var path = Path.Combine(folder, "ledger.db");
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, Owner)); LedgerDomain At(int container) => new("character", Owner, container);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-10); long gil = 50_000, body = 0, armoury = 0, evidence = 0, flows = 1000;
        long Mono(int s) => (1000L + s) * frequency; ObservationId Proof() => new(session.Id, CauseLogContracts.LogSource, ++evidence);
        CaptureEnvelope Record(int s, bool first, long change, uint? crossed, params (int Container, AssetKey Asset, long? Before, long After)[] items)
        {
            var before = gil; gil += change; var gear = items.Any(item => item.Container == 3500); var updates = items.GroupBy(item => item.Container)
                .Select(group => new DomainUpdate(At(group.Key), 1, first, true, [.. group.Select(item => new BalanceValue(item.Asset, "Item", false, item.Before, item.After))])).ToList();
            if (change != 0 || first && !gear) updates.Add(new(At(2000), 1, first, true, [new(Gil, "Gil", true, first ? null : before, gil)]));
            return new(session.Character, new(session.Id, gear ? CharacterArmouryProjector.Source : CharacterInventoryProjector.Source, gear ? ++armoury : ++body), start.AddSeconds(s), Mono(s), "offline-cost/v1", "synthetic", [.. updates],
                change == 0 ? [] : [new(At(2000), Gil, "Gil", true, FlowKind.Unknown, Math.Abs(change), Confidence.Unclassified, true, "synthetic" + (crossed is null ? "" : CharacterInventoryProjector.CrossingEvidence), change < 0)]) { Place = new(crossed ?? 129) };
        }

        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        void Save(CaptureEnvelope value) => check(writer.TryEnqueue(value) == AdmissionResult.Accepted, "A synthetic record was refused.");
        long clock = 0; var made = new List<CaptureEnvelope>(); CaptureEnvelope teleport, repair, put, taken, gear, unknown;
        await using (var pipeline = new CharacterCausePipeline(value => { lock (made) made.Add(value); return writer.TryEnqueue(value); }, clock: () => Volatile.Read(ref clock)))
        {
            pipeline.Begin(session); Save(Record(0, true, 0, null, (0, Potion, null, 6), (1, Potion, null, 4))); Save(Record(0, true, 0, null, (3500, Sword, null, 1)));
            void See(CaptureEnvelope quantity, IReadEvidence? proof) { Save(quantity); check(pipeline.AddQuantity(quantity), "The pipeline refused a record."); if (proof is null) return; Save(proof.Original(session.Character)); check(pipeline.AddMove(proof), "The pipeline refused evidence."); }
            teleport = Record(10, false, -210, 132); See(teleport, GilPayment.Of(teleport, FlowCause.Teleport, Proof()));
            repair = Record(20, false, -840, null); See(repair, GilPayment.Of(repair, FlowCause.Repair, Proof()));
            put = Record(30, false, 0, null, (0, Potion, 6, 0), (1, Potion, 4, 3)); See(put, new MarketListingChange(put, 0xa1, Potion, 0, 7).Saved(Proof()));
            taken = Record(40, false, 0, null, (0, Potion, 0, 7)); See(taken, new MarketListingChange(taken, 0xa1, Potion, 7, 0).Saved(Proof()));
            gear = Record(50, false, 0, null, (3500, Sword, 1, 0)); See(gear, new MarketListingChange(gear, 0xa1, Sword, 0, 1).Saved(Proof()));
            unknown = Record(60, false, -55, 130); See(unknown, null);
            var wait = Stopwatch.StartNew(); Volatile.Write(ref clock, Mono(62));
            while (wait.Elapsed < TimeSpan.FromSeconds(20)) { lock (made) if (made.Count >= 5) break; await Task.Delay(20); }
        }
        await writer.FlushAsync();
        check(made.Count == 5 && made.All(value => ReadEvidence.IsClassification(value.ContractVersion) && Verified(path, value) == value.Flows.Length), "A proven change was refused: " + string.Join(", ", made.Select(value => $"{value.Flows[0].Cause}={Verified(path, value)}/{value.Flows.Length}")));

        var reader = new LedgerReader(path, session.Character, LedgerPurpose.Character); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(5)); var money = await reader.MoneyFlowAsync(range);
        long Spent(FlowCause cause) => money.Sources.SingleOrDefault(row => row.Cause == cause)?.EstimatedExpense ?? 0;
        check(money.Income(true) == 0 && money.Expense(true) == 1050 && Spent(FlowCause.Teleport) == 210 && Spent(FlowCause.Repair) == 840 && money.Sources.Length == 2 &&
            money is { UnresolvedOut: 55, UnresolvedIn: 0, MovedIn: 0, MovedOut: 0, ObservedNet: -1105 }, "The costs are not in the expenses, or a listing is: " + money);
        var trend = await reader.MoneyTrendAsync(range, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(trend.Points.Sum(p => p.Amounts.Expense(true)) == 1050 && trend.Points.Sum(p => p.UnresolvedOut) == 55 && trend.Points.Sum(p => p.MovedIn + p.MovedOut) == 0, "The chart has other totals than the summary.");
        var all = await reader.ActivitiesAsync(new(range)); LedgerActivity[] Of(FlowCause cause) => [.. all.Items.Where(row => row.Cause == cause)]; var listed = Of(FlowCause.MarketListing);
        check(all.Items.Length == 8 && Of(FlowCause.Teleport).Length == 1 && Of(FlowCause.Repair).Length == 1 && listed.Length == 3 && listed.All(row => row is { FlowKind: FlowKind.Transfer, Confidence: Confidence.Estimated, HasGap: false, HasAdditionalChanges: false }) &&
            listed.Select(row => row.Amounts.Single().Change).SequenceEqual([-1L, 7L, -7L]), "A cost or a listing is not one row: " + string.Join(" | ", all.Items));
        foreach (var (cause, count) in new[] { (FlowCause.Teleport, 1), (FlowCause.Repair, 1), (FlowCause.MarketListing, 3) })
            check((await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = cause })).Items.Length == count, "Records cannot be chosen by their source: " + cause);
        check((await reader.ActivitiesAsync(money.History(false))).Items.Select(row => row.Cause).ToHashSet().SetEquals([FlowCause.Teleport, FlowCause.Repair]) && (await reader.ActivitiesAsync(money.History(true))).Items.IsEmpty &&
            (await reader.ActivitiesAsync(money.UnresolvedHistory())).Items.Single().UnresolvedAmount is { Decrease: 55 }, "The lists of expenses and unknown gil are wrong.");
        foreach (var row in all.Items.Where(row => row.Cause != FlowCause.Unspecified))
        {
            var detail = await reader.ActivityDetailAsync(row.RootCommit, all.Fence, all.Dataset, all.Revision);
            check(detail.Records.Length == 3 && detail.Records.Count(r => r.RecordedEvidence is not null) == 1 && detail.Records.All(r => r.SavedCauses.Length == 1 && r.SavedCauses[0].Logs.Length == 1), "The evidence cannot be read back: " + row.Cause);
            // Only gil records have a list of nearby notifications.
            if (row.Cause != FlowCause.MarketListing) check(await reader.CauseLogWindowAsync(row.RootCommit, all.Fence, all.Dataset, all.Revision) is { Logs.IsEmpty: true }, "Evidence is listed as a damaged game notification: " + row.Cause);
        }

        // Forged or repeated classifications never count.
        var spend = Record(70, false, -300, null); Save(spend); var proof = GilPayment.Of(spend, FlowCause.Repair, Proof())!; Save(proof.Original(session.Character));
        var drop = Record(71, false, 0, null, (0, Potion, 7, 5), (1, Potion, 3, 2)); Save(drop); var gone = new MarketListingChange(drop, 0xa1, Potion, 0, 3).Saved(Proof()); Save(gone.Original(session.Character));
        var other = Record(72, false, -300, null); Save(other); ObservationId Next() => new(session.Id, CauseLogContracts.FlowSource, ++flows);
        var cost = proof.Build(spend, Next()); var move = gone.Build(drop, Next()); CaptureEnvelope With(CaptureEnvelope value, params FlowLeg[] legs) => value with { Id = Next(), Flows = [.. legs] };
        var forged = new (string Name, CaptureEnvelope Value)[]
        {
            ("evidence never saved", GilPayment.Of(other, FlowCause.Repair, new(session.Id, CauseLogContracts.LogSource, 900))!.Build(other, Next())), ("other record", With(cost, cost.Flows[0] with { QuantityObservation = other.Id.ToString() }) with { ObservedAt = other.ObservedAt, MonotonicTicks = other.MonotonicTicks }),
            ("other amount", With(cost, cost.Flows[0] with { Quantity = 299 })), ("as a move", With(cost, cost.Flows[0] with { Kind = FlowKind.Transfer })), ("as a teleport", With(cost, cost.Flows[0] with { Cause = FlowCause.Teleport })),
            ("confirmed", With(cost, cost.Flows[0] with { Confidence = Confidence.Confirmed })), ("other receipt", With(cost, cost.Flows[0] with { ReceiptId = Guid.NewGuid() })), ("as another contract", cost with { Id = Next(), ContractVersion = MarketListing.Version }),
            ("one of two places", With(move, move.Flows[0])), ("a listing as income", With(move, [.. move.Flows.Select(leg => leg with { Kind = FlowKind.Acquisition })])), ("a listing as a discard", With(move, [.. move.Flows.Select(leg => leg with { Cause = FlowCause.ItemDiscard })])),
        };
        foreach (var (_, value) in forged) Save(value);
        Save(cost); Save(move); Save(cost with { Id = Next() }); Save(move with { Id = Next() }); await writer.FlushAsync(); var after = await reader.MoneyFlowAsync(range);
        foreach (var (name, value) in forged) check(Verified(path, value) == 0, "A forged classification was accepted: " + name);
        check(Verified(path, cost) == 1 && Verified(path, move) == 2, "The honest classifications were refused.");
        check(after.Expense(true) == 1350 && after.UnresolvedOut == 355 && after.Income(true) == 0, "A forged or repeated cost counted: " + after);
        var owned = await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = FlowCause.MarketListing }); check(owned.Items.Length == 4 && owned.Items[0].Amounts.Single().Change == -3, "A repeated listing is a second row.");

        // Items given to the retainer or the saddlebag. The evidence proves them again when they are saved, and they are no gil.
        var given = Record(80, false, 0, null, (0, Potion, 5, 1)); Save(given); var stored = Record(81, false, 0, null, (0, Potion, 1, 0), (1, Potion, 2, 0)); Save(stored);
        var toKeeper = new ItemMove(Proof(), Guid.NewGuid(), OwnStore.Retainer, 0xa1, Potion, given.Id.ToString(), 3, 7, given.ObservedAt, given.MonotonicTicks); var toBag = new ItemMove(Proof(), Guid.NewGuid(), OwnStore.Saddlebag, Owner, Potion, stored.Id.ToString(), 0, 3, stored.ObservedAt, stored.MonotonicTicks);
        Save(toKeeper.Original(session.Character)); Save(toBag.Original(session.Character)); var first = toKeeper.Build(given, Next()); var second = toBag.Build(stored, Next());
        var wrong = new[] { With(first, first.Flows[0] with { Cause = FlowCause.SaddlebagItem }), With(first, first.Flows[0] with { Kind = FlowKind.Expenditure }), With(second, second.Flows[0]), first with { Id = Next(), ContractVersion = MarketListing.Version } };
        foreach (var value in wrong) Save(value); Save(first); Save(second); await writer.FlushAsync();
        check(wrong.All(value => Verified(path, value) == 0) && Verified(path, first) == 1 && Verified(path, second) == 2, "A forged move was accepted, or an honest one refused.");
        foreach (var (cause, count) in new[] { (FlowCause.RetainerItem, -4L), (FlowCause.SaddlebagItem, -3L) })
        {
            var moved = await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = cause }); check(moved.Items is [{ FlowKind: FlowKind.Transfer, HasGap: false } only] && only.Cause == cause && only.Amounts.Single().Change == count, "A move is not one row: " + cause);
            var detail = await reader.ActivityDetailAsync(moved.Items[0].RootCommit, moved.Fence, moved.Dataset, moved.Revision); check(detail.Records.Any(r => r.RecordedEvidence is ItemMove), "The evidence of a move cannot be read back: " + cause);
        }
        // Currencies have a record of their own. A received one, and both sides of an exchange.
        var poetics = new AssetKey(AssetNamespace.Item, 28); long wallets = 0; CaptureEnvelope Wallet(int s, long? before, long after) => new(session.Character, new(session.Id, CharacterCurrencyProjector.Source, ++wallets), start.AddSeconds(s), Mono(s), "offline-cost/v1", "synthetic",
            [new(At(CharacterCurrencyProjector.WalletContainer(28)), 1, before is null, true, [new(poetics, "Item 28", true, before, after)])], before is null ? [] : [new(At(CharacterCurrencyProjector.WalletContainer(28)), poetics, "Item 28", true, FlowKind.Unknown, Math.Abs(after - before.Value), Confidence.Unclassified, true, "synthetic", after < before)]);
        Save(Wallet(84, null, 900)); var gained = Wallet(85, 900, 1030); Save(gained); var paid = Wallet(90, 1030, 935); Save(paid); var bought = Record(90, false, 0, null, (0, Potion, 0, 2)); Save(bought); var unnamed = Wallet(95, 935, 930); Save(unnamed);
        ItemNotice Notice(CaptureEnvelope q, FlowCause cause, AssetKey asset, bool outward, uint id, long count, AssetKey? against, long much) => new(Proof(), Guid.NewGuid(), cause, asset, outward, [new(id, count)], against, much, q.Id.ToString(), q.ObservedAt, q.MonotonicTicks);
        var told = Notice(gained, FlowCause.CurrencyObtained, poetics, false, 657, 130, null, 0); var give = Notice(paid, FlowCause.ItemExchange, poetics, true, 1946, 95, Potion, 2); var get = Notice(bought, FlowCause.ItemExchange, Potion, false, 1946, 2, poetics, 95); var untrue = Notice(unnamed, FlowCause.ItemExchange, poetics, true, 1946, 5, Potion, 1);
        foreach (var value in new[] { told, give, get, untrue }) Save(value.Original(session.Character));
        var tellings = new[] { told.Build(gained, Next()), give.Build(paid, Next()), get.Build(bought, Next()) }; var lie = untrue.Build(unnamed, Next());
        var lies = new[] { With(lie, lie.Flows[0] with { Quantity = 4 }), With(lie, lie.Flows[0] with { Cause = FlowCause.CurrencyObtained }), With(lie, lie.Flows[0] with { CauseObservation = told.Id.ToString() }), With(lie, lie.Flows[0] with { Domain = At(2000) }) };
        foreach (var value in lies.Concat(tellings)) Save(value); Save(With(tellings[0], tellings[0].Flows[0])); await writer.FlushAsync();
        check(lies.All(value => Verified(path, value) == 0) && tellings.All(value => Verified(path, value) == 1), "A forged currency source was accepted, or an honest one refused.");
        var tomes = await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = FlowCause.CurrencyObtained }); check(tomes.Items is [{ FlowKind: FlowKind.Acquisition, HasGap: false }] && tomes.Items[0].Amounts.Single() is { Change: 130, IsCurrency: true }, "A received currency is not one row.");
        var trades = await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = FlowCause.ItemExchange }); check(trades.Items.Length == 2 && trades.Items.All(row => row.FlowKind == FlowKind.Conversion) && trades.Items.Select(row => row.Amounts.Single().Change).ToHashSet().SetEquals([-95L, 2L]), "The sides of an exchange are not two rows.");
        foreach (var row in tomes.Items.Concat(trades.Items)) { var page = row.Cause == FlowCause.ItemExchange ? trades : tomes; check((await reader.ActivityDetailAsync(row.RootCommit, page.Fence, page.Dataset, page.Revision)) is var detail && detail.Records.Length == 3 && detail.Records.Any(r => r.RecordedEvidence is ItemNotice) && detail.Records.All(r => r.SavedCauses.Length == 1), "The message of a currency cannot be read back."); }
        var last = await reader.MoneyFlowAsync(range); check(last.Expense(true) == after.Expense(true) && last.Income(true) == 0 && last.UnresolvedOut == after.UnresolvedOut, "A moved item or a currency changed the gil totals.");

        // Gil with a named reason: a quest that also gave an item, the company chest, a trade in both directions, and a donation.
        var matcher = new CharacterCauseMatcher(frequency); matcher.Begin(session); var named = new List<CaptureEnvelope>();
        void Tell(CaptureEnvelope q, params (uint Id, AssetKey Asset, long Count, long Gil, uint Quest, CauseActor Actor)[] messages)
        {
            Save(q); matcher.AddQuantity(q);
            foreach (var m in messages) { var log = new CauseLog(Proof(), Guid.NewGuid(), m.Id, m.Actor, m.Asset, m.Count, m.Gil, q.ObservedAt, q.MonotonicTicks, Place: new(132), Quest: m.Quest); Save(new(session.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(log), [], [])); check(matcher.AddLog(log), "The matcher refused a message: " + m.Id); }
            foreach (var value in matcher.Advance(q.MonotonicTicks + 2 * frequency)) { var moved = value with { Id = Next() }; Save(moved); named.Add(moved); }
        }
        Tell(Record(100, false, 289, null, (0, Potion, 2, 4)), (1605, Gil, 289, 0, 65541, CauseActor.Unknown), (1233, Potion, 2, 0, 0, CauseActor.Local)); Tell(Record(104, false, -5000, null), (1853, Gil, 5000, 0, 0, CauseActor.Unknown)); Tell(Record(108, false, 3000, null), (1856, Gil, 3000, 0, 0, CauseActor.Unknown));
        Tell(Record(112, false, -400, null, (0, Potion, 4, 6)), (10921, Gil, 400, 0, 0, CauseActor.Unknown), (10922, Potion, 2, 0, 0, CauseActor.Unknown)); Tell(Record(116, false, 900, null, (0, Potion, 6, 3)), (7993, Potion, 3, 900, 0, CauseActor.Unknown)); await writer.FlushAsync();
        check(named.Count == 7 && named.All(value => Verified(path, value) == value.Flows.Length), "Gil with a named reason was refused: " + string.Join(", ", named.Select(value => $"{value.Flows[0].Cause}={Verified(path, value)}")));
        var full = await reader.MoneyFlowAsync(range); (long In, long Out) Part(FlowCause cause) => full.Sources.SingleOrDefault(row => row.Cause == cause) is { } row ? (row.EstimatedIncome, row.EstimatedExpense) : default;
        check(full.Income(true) == 4189 && full.Expense(true) == last.Expense(true) + 5400 && full.UnresolvedOut == last.UnresolvedOut && full.UnresolvedIn == last.UnresolvedIn && Part(FlowCause.QuestGil) == (289, 0) && Part(FlowCause.CompanyChestPut) == (0, 5000) && Part(FlowCause.CompanyChestTaken) == (3000, 0) && Part(FlowCause.Donation) == (900, 0) && Part(FlowCause.ItemHandedOver) == (0, 400), "The named gil is in another total: " + full);
        var quest = (await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = FlowCause.QuestGil })); check(quest.Items is [{ HasGap: false }] && quest.Items[0].Causes.ToHashSet().SetEquals([FlowCause.QuestGil, FlowCause.ItemObtained]) && (await reader.ActivityDetailAsync(quest.Items[0].RootCommit, quest.Fence, quest.Dataset, quest.Revision)).Records.Count(r => r.RecordedCauseLog?.Quest == 65541) == 1, "The quest cannot be read back.");

        // An exchange at a shop. The wallet, the bags and the armoury are three records, and only the one that paid is a row of its own.
        var token = new AssetKey(AssetNamespace.Item, 35831); var blade = new AssetKey(AssetNamespace.Item, 1602);
        TradeSide Side(AssetKey asset, long change, CaptureEnvelope record) => new(asset, change, record.Id.ToString());
        ShopTrade[] Exchange(ShopOffer offer, params (AssetKey Asset, long Change, CaptureEnvelope Record)[] sides) => [.. sides.Select(side => new ShopTrade(Proof(), Guid.NewGuid(), offer, 1, [.. sides.Select(s => Side(s.Asset, s.Change, s.Record))], side.Asset, side.Record.Id.ToString(), side.Record.ObservedAt, side.Record.MonotonicTicks))];
        Save(Record(119, true, 0, null, (2, token, null, 5))); var weapon = new ShopOffer(6, [new(poetics, 350), new(token, 1)], [new(blade, 1)]); var fee = Wallet(120, 930, 580); var coin = Record(120, false, 0, null, (2, token, 5, 4)); var arm = Record(120, false, 0, null, (3500, blade, 0, 1));
        var swap = Exchange(weapon, (poetics, -350, fee), (token, -1, coin), (blade, 1, arm)); CaptureEnvelope[] three = [fee, coin, arm]; foreach (var q in three) Save(q); foreach (var proven in swap) Save(proven.Original(session.Character));
        // The same kind of exchange, but the potion came together with something else, so that record stays a row.
        var drink = new ShopOffer(5, [new(poetics, 10)], [new(Potion, 1)]); var cheap = Wallet(130, 580, 570); var mixed = Record(130, false, 0, null, (0, Potion, 3, 4), (2, token, 4, 6)); Save(cheap); Save(mixed); var small = Exchange(drink, (poetics, -10, cheap), (Potion, 1, mixed)); foreach (var proven in small) Save(proven.Original(session.Character));
        // An item that taught something.
        var study = Record(140, false, 0, null, (0, Potion, 4, 3)); Save(study); var learned = new ItemLearned(Proof(), Guid.NewGuid(), Potion, study.Id.ToString(), study.ObservedAt, study.MonotonicTicks); Save(learned.Original(session.Character));
        var honest = swap.Select((proven, i) => proven.Build(three[i], Next())).Concat([small[0].Build(cheap, Next()), small[1].Build(mixed, Next()), learned.Build(study, Next())]).ToArray();
        var untold = Wallet(150, 570, 220); Save(untold); var never = new ShopTrade(Proof(), Guid.NewGuid(), plainOffer, 1, [Side(poetics, -350, untold), Side(blade, 1, arm)], poetics, untold.Id.ToString(), untold.ObservedAt, untold.MonotonicTicks);
        var fakes = new[] { never.Build(untold, Next()), With(honest[0], honest[0].Flows[0] with { Quantity = 349 }), With(honest[0], honest[0].Flows[0] with { Kind = FlowKind.Expenditure }), With(honest[0], honest[0].Flows[0] with { Cause = FlowCause.ItemUse }), With(honest[0], honest[0].Flows[0] with { CauseObservation = swap[1].Id.ToString() }),
            With(honest[5], honest[5].Flows[0] with { Cause = FlowCause.ItemDiscard }), With(honest[5], honest[5].Flows[0] with { Confidence = Confidence.Confirmed }), honest[5] with { Id = Next(), ContractVersion = ShopTrade.Version } };
        foreach (var value in fakes) Save(value); foreach (var value in honest) Save(value); Save(honest[0] with { Id = Next() }); await writer.FlushAsync();
        check(fakes.All(value => Verified(path, value) == 0) && honest.All(value => Verified(path, value) == 1), "A forged exchange or use was accepted, or an honest one refused.");
        var late = new HistoryRange(start.AddSeconds(119.5), start.AddMinutes(5)); var newest = await reader.ActivitiesAsync(new(late)); LedgerActivity RowOf(CaptureEnvelope q) => newest.Items.Single(row => row.ObservedAt == q.ObservedAt && row.Amounts.Any(a => a.Change is not null && q.Updates.SelectMany(u => u.Values).Any(v => v.Asset == a.Asset && v.After - v.Before == a.Change)));
        check(RowOf(fee) is { Cause: FlowCause.ItemExchange, TradedElsewhere: false } lead && lead.Traded.Select(a => (a.Asset, a.Change)).ToHashSet().SetEquals([(token, (long?)-1), (blade, (long?)1)]) && RowOf(coin) is { TradedElsewhere: true, Traded.IsEmpty: true } && RowOf(arm) is { TradedElsewhere: true }, "The records of one exchange are not one row.");
        check(RowOf(cheap) is { Cause: FlowCause.ItemExchange, TradedElsewhere: false, Traded.IsEmpty: true } && RowOf(mixed) is { TradedElsewhere: false, Traded.IsEmpty: true }, "A record with something else in it was put into the row of an exchange.");
        check(RowOf(study) is { Cause: FlowCause.ItemUse, TradedElsewhere: false, Traded.IsEmpty: true } && RowOf(untold) is { Cause: FlowCause.Unspecified, Traded.IsEmpty: true }, "A used item is not named, or an exchange that was never proven is shown.");
        foreach (var (q, count) in new[] { (fee, 3), (arm, 3), (study, 3) }) { var read = await reader.ActivityDetailAsync(RowOf(q).RootCommit, newest.Fence, newest.Dataset, newest.Revision); check(read.Records.Length == count && read.Records.Any(r => r.RecordedEvidence is ShopTrade or ItemLearned) && read.Records.All(r => r.SavedCauses.Length == 1), "The evidence of an exchange or a use cannot be read back."); }
        // A page that ends between the records still shows the whole exchange, and the gil totals stay.
        var narrow = await reader.ActivitiesAsync(new HistoryFilter(late) { Cause = FlowCause.ItemExchange }); check(narrow.Items.Count(row => !row.TradedElsewhere) == 3 && narrow.Items.Single(row => row.Amounts.Any(a => a.Change == -350)).Traded.Length == 2, "The chosen source does not show the whole exchange.");
        var sum = await reader.MoneyFlowAsync(range); check(sum.Income(true) == full.Income(true) && sum.Expense(true) == full.Expense(true) && sum.UnresolvedOut == full.UnresolvedOut, "An exchange changed the gil totals.");

        await OpenedAsync();

        // Items that are opened. What left and what came out of it can be in several records, and at a person seconds apart.
        async Task OpenedAsync()
        {
            AssetKey pack = new(AssetNamespace.Item, 10128), coffer = new(AssetNamespace.Item, 38398), box = new(AssetNamespace.Item, 31357), ring = new(AssetNamespace.Item, 1700), map = new(AssetNamespace.Item, 6688), key = new(AssetNamespace.EventItem, 2001087);
            CaptureEnvelope Key(int s, long? before, long after) => new(session.Character, new(session.Id, CharacterKeyItemsProjector.Source, ++wallets), start.AddSeconds(s), Mono(s), "offline-cost/v1", "synthetic",
                [new(At(2004), 1, before is null, true, before is null ? [] : [new(key, "EventItem", false, before, after)])], before is null ? [] : [new(At(2004), key, "EventItem", false, FlowKind.Unknown, 1, Confidence.Unclassified, true, "synthetic", false)]);
            ItemOpened[] Opened(OpenedBy by, params (AssetKey Asset, long Change, CaptureEnvelope Record)[] sides) => [.. sides.Select(side => new ItemOpened(Proof(), Guid.NewGuid(), by, [.. sides.Select(s => Side(s.Asset, s.Change, s.Record))], side.Asset, side.Record.Id.ToString(), side.Record.ObservedAt, side.Record.MonotonicTicks))];
            Save(Record(159, true, 0, null, (2, token, null, 6), (2, pack, null, 3), (2, coffer, null, 2), (2, box, null, 4), (2, map, null, 1))); Save(Key(159, null, 0));
            var one = Record(170, false, 0, null, (2, pack, 3, 2), (2, ring, 0, 1)); var opened = Record(180, false, 0, null, (2, coffer, 2, 1)); var worn = Record(180, false, 0, null, (3500, blade, 1, 2)); var gave = Record(190, false, 0, null, (2, box, 4, 3)); var found = Record(198, false, 0, null, (2, ring, 1, 2)); var read = Record(210, false, 0, null, (2, map, 1, 0)); var made = Key(210, 0, 1);
            CaptureEnvelope[] records = [one, opened, worn, gave, found, read, made]; foreach (var q in records) Save(q);
            var proofs = Opened(OpenedBy.Bag, (pack, -1, one), (ring, 1, one)).Concat(Opened(OpenedBy.Bag, (coffer, -1, opened), (blade, 1, worn))).Concat(Opened(OpenedBy.Appraiser, (box, -1, gave), (ring, 1, found))[..1]).Concat(Opened(OpenedBy.Map, (map, -1, read), (key, 1, made))).ToArray(); foreach (var proven in proofs) Save(proven.Original(session.Character));
            CaptureEnvelope Parent(ItemOpened proof) => records.Single(q => q.Id.ToString() == proof.Quantity); var tells = new CauseLog(Proof(), Guid.NewGuid(), 7431, CauseActor.Unknown, ring, 1, 0, found.ObservedAt, found.MonotonicTicks); Save(new(session.Character, tells.Id, tells.ObservedAt, tells.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(tells), [], []));
            var good = proofs.Select(proof => proof.Build(Parent(proof), Next())).ToList(); var matcher = new CharacterCauseMatcher(System.Diagnostics.Stopwatch.Frequency); matcher.Begin(session); matcher.AddQuantity(found); matcher.AddLog(tells); var log = matcher.Advance(found.MonotonicTicks + 3 * System.Diagnostics.Stopwatch.Frequency); check(log.Length == 1, "The message about an appraised item was not matched."); good.Add(log[0] with { Id = Next() });
            var bad = new[] { With(good[0], good[0].Flows[0] with { Quantity = 2 }), With(good[0], good[0].Flows[0] with { Cause = FlowCause.ItemAppraised }), With(good[0], good[0].Flows[0] with { Kind = FlowKind.Expenditure }), With(good[1], good[1].Flows[0] with { Kind = FlowKind.Acquisition }), With(good[1], good[1].Flows[0] with { Confidence = Confidence.Confirmed }), With(good[2], good[2].Flows[0] with { CauseObservation = proofs[3].Id.ToString() }), With(good[5], good[5].Flows[0] with { Cause = FlowCause.ItemOpened }), good[4] with { Id = Next(), ContractVersion = ShopTrade.Version } };
            foreach (var value in bad) Save(value); foreach (var value in good) Save(value); Save(good[0] with { Id = Next() }); await writer.FlushAsync();
            check(bad.All(value => Verified(path, value) == 0) && good.All(value => Verified(path, value) == 1), "A forged opening was accepted, or an honest one refused: " + string.Join(' ', bad.Concat(good).Select(value => Verified(path, value))));
            var latest = await reader.ActivitiesAsync(new(new(start.AddSeconds(165), start.AddMinutes(5)))); LedgerActivity Row(CaptureEnvelope q) => latest.Items.Single(row => row.ObservedAt == q.ObservedAt && row.Amounts.Any(a => a.Change is not null && q.Updates.SelectMany(u => u.Values).Any(v => v.Asset == a.Asset && v.After - v.Before == a.Change)));
            check(Row(one) is { Cause: FlowCause.ItemOpened, TradedElsewhere: false, Traded.IsEmpty: true, FlowKind: FlowKind.Conversion } && Row(opened) is { Cause: FlowCause.ItemOpened, TradedElsewhere: false, Traded: [{ Change: 1 } blades] } && blades.Asset == blade && Row(worn) is { TradedElsewhere: true, TradedAs: FlowCause.ItemOpened }, "What came out of a coffer is not in its row.");
            check(Row(gave) is { Cause: FlowCause.ItemAppraised, TradedElsewhere: false, Traded: [{ Change: 1 } rings] } && rings.Asset == ring && Row(found) is { Cause: FlowCause.ItemAppraised, TradedElsewhere: true, TradedAs: FlowCause.ItemAppraised }, "An item that was appraised seconds later is not in the row of its box.");
            check(Row(read) is { Cause: FlowCause.MapDeciphered, Traded: [{ Change: 1 } keys] } && keys.Asset == key && Row(made) is { TradedElsewhere: true, TradedAs: FlowCause.MapDeciphered } && RowOf(coin) is { TradedElsewhere: true, TradedAs: FlowCause.ItemExchange }, "A deciphered map is not one row.");
            var detail = await reader.ActivityDetailAsync(Row(opened).RootCommit, latest.Fence, latest.Dataset, latest.Revision); check(detail.Records.Any(r => r.RecordedEvidence is ItemOpened { By: OpenedBy.Bag }), "The evidence of an opened item cannot be read back.");
            check((await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = FlowCause.ItemOpened })).Items.Count(row => !row.TradedElsewhere) == 2, "Opened items cannot be chosen by their source.");
            // Outside duties: a coffer, and an item after an enemy fell. Without a place neither is kept.
            var gained = new[] { (Record(230, false, 0, 956, (2, ring, 2, 3)), true), (Record(236, false, 0, 956, (2, ring, 3, 4)), false) }; var named = new List<CaptureEnvelope>();
            foreach (var (q, loot) in gained) { Save(q); var said = new CauseLog(Proof(), Guid.NewGuid(), 1232, CauseActor.Local, ring, 1, 0, q.ObservedAt, q.MonotonicTicks, Place: new(956), Loot: loot, Drop: !loot); Save(new(session.Character, said.Id, said.ObservedAt, said.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(said), [], [])); matcher.Begin(session); matcher.AddQuantity(q); matcher.AddLog(said); named.Add(matcher.Advance(q.MonotonicTicks + 3 * System.Diagnostics.Stopwatch.Frequency)[0] with { Id = Next() }); }
            var wrong = With(named[1], named[1].Flows[0] with { Cause = FlowCause.DutyLoot }); Save(wrong); foreach (var value in named) Save(value); await writer.FlushAsync(); latest = await reader.ActivitiesAsync(new(new(start.AddSeconds(165), start.AddMinutes(5))));
            check(Verified(path, wrong) == 0 && named.All(value => Verified(path, value) == 1) && Row(gained[0].Item1) is { Cause: FlowCause.DutyLoot, FlowKind: FlowKind.Acquisition, Place.Duty: 0 } && Row(gained[1].Item1) is { Cause: FlowCause.EnemyDrop, FlowKind: FlowKind.Acquisition }, "What was found outside duties has another source.");
            // Items whose message names the reason, one after another.
            var step = 0; foreach (var (id, before, now, cause, kind) in new[] { (1852u, 4, 1, FlowCause.CompanyItemPut, FlowKind.Expenditure), (1855u, 1, 3, FlowCause.CompanyItemTaken, FlowKind.Acquisition), (3512u, 3, 4, FlowCause.FishCaught, FlowKind.Acquisition), (3988u, 4, 6, FlowCause.PrizeWon, FlowKind.Acquisition), (1415u, 6, 7, FlowCause.ServerBonus, FlowKind.Acquisition), (5841u, 7, 5, FlowCause.ItemUse, FlowKind.Expenditure) })
            {
                var q = Record(242 + 4 * step++, false, 0, null, (2, ring, before, now)); Save(q); var said = new CauseLog(Proof(), Guid.NewGuid(), id, CauseActor.Local, ring, Math.Abs(now - before), 0, q.ObservedAt, q.MonotonicTicks); Save(new(session.Character, said.Id, said.ObservedAt, said.MonotonicTicks, "cause-log/v1", System.Text.Json.JsonSerializer.Serialize(said), [], []));
                matcher.Begin(session); matcher.AddQuantity(q); matcher.AddLog(said); var match = matcher.Advance(q.MonotonicTicks + 3 * System.Diagnostics.Stopwatch.Frequency); check(match.Length == 1, "A named item was not matched: " + id);
                var honest = match[0] with { Id = Next() }; var forged = With(honest, honest.Flows[0] with { Cause = FlowCause.ItemObtained }); var certain = With(honest, honest.Flows[0] with { Confidence = Confidence.Confirmed }); Save(forged); Save(certain); Save(honest); await writer.FlushAsync(); latest = await reader.ActivitiesAsync(new(new(start.AddSeconds(165), start.AddMinutes(5))));
                var row = Row(q); check(Verified(path, forged) == 0 && Verified(path, honest) == 1 && row.Cause == cause && row.FlowKind == kind, "A named item was stored with another source: " + id);
                check(Verified(path, certain) == 0, "A named item was stored as certain: " + id);
                check((await reader.ActivitiesAsync(new HistoryFilter(range) { Cause = cause })).Items.Any(found => found.RootCommit == row.RootCommit), "A named item cannot be chosen by its source: " + id);
            }
            var after = await reader.MoneyFlowAsync(range); check(after.Income(true) == sum.Income(true) && after.Expense(true) == sum.Expense(true) && after.UnresolvedOut == sum.UnresolvedOut && after.UnresolvedIn == sum.UnresolvedIn, "An opened item changed the gil totals.");
        }
    }

    private static readonly ShopOffer plainOffer = new(7, [new(new(AssetNamespace.Item, 28), 350)], [new(new(AssetNamespace.Item, 1602), 1)]);

    private static long Verified(string path, CaptureEnvelope value)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT coalesce(sum(f.verified),0) FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id WHERE o.stable_id=$id"; cmd.Parameters.AddWithValue("$id", value.Id.ToString()); return (long)cmd.ExecuteScalar()!;
    }
}
