using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class ShopTradeChecks
{
    private const long Second = 1000; private const ulong Self = 9975;
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly DateTimeOffset At = new(2026, 12, 30, 15, 10, 0, TimeSpan.Zero);
    private static AssetKey Item(uint id, bool hq = false) => new(AssetNamespace.Item, id, hq);
    private static readonly AssetKey Tome = Item(48), Poetics = Item(28), Book = Item(52581), Token = Item(35831), Sword = Item(1601), Shield = Item(1602), Potion = Item(4551);
    private static readonly Dictionary<uint, uint> Tomestones = new() { [1] = 28, [2] = 48 };

    private static CaptureEnvelope Own(long sequence, long ticks, params (AssetKey Asset, long Before, long After)[] rows)
    {
        int Place(AssetKey asset) => ItemNotice.IsWallet(asset) ? CharacterCurrencyProjector.WalletContainer(asset.Id) : asset == Sword || asset == Shield ? 3500 : 0;
        var source = ItemNotice.IsWallet(rows[0].Asset) ? CharacterCurrencyProjector.Source : Place(rows[0].Asset) == 3500 ? CharacterArmouryProjector.Source : CharacterInventoryProjector.Source;
        return new(Session.Character, new(Session.Id, source, sequence), At, ticks, "offline/v1", "synthetic", [.. rows.GroupBy(row => Place(row.Asset)).Select(group =>
            new DomainUpdate(new("character", Self, group.Key), 1, false, true, [.. group.Select(row => new BalanceValue(row.Asset, "Item " + row.Asset.Id, ItemNotice.IsWallet(row.Asset), row.Before, row.After))]))], []);
    }
    private static ShopOffer Line(uint shop, (uint, uint, bool)[] gives, params (uint Id, uint Count, byte Type)[] costs) =>
        ShopOffers.Read(shop, gives, costs.Select(cost => new ShopOffers.Cost(cost.Id, cost.Count, cost.Type, 0)), Tomestones)!;

    public static void Run(Action<bool, string> check)
    {
        long made = 0; ObservationId Next() => new(Session.Id, CauseLogContracts.LogSource, ++made); ObservationId Flow() => new(Session.Id, CauseLogContracts.FlowSource, ++made);
        var book = Line(1770994, [(52581, 1, false), (0, 0, false)], (2, 950, 2), (0, 0, 0)); var potions = Line(5, [(4551, 3, false)], (1, 10, 2)); var weapon = Line(6, [(1601, 1, false), (1602, 1, false)], (2, 350, 2), (35831, 1, 0)); var plain = Line(7, [(1601, 1, false)], (2, 350, 2));
        check(book is { Costs: [{ Asset.Id: 48, Count: 950 }], Received: [{ Asset.Id: 52581, Count: 1 }] } && weapon is { Costs.Length: 2, Received.Length: 2 }, "A line of a shop is not read.");
        // Costs that are named in another way, gil, unknown tomestones and collectables are not guessed.
        ShopOffer? Odd(uint id, uint count, byte type, ushort rating = 0) => ShopOffers.Read(1, [(4551, 1, false)], [new(id, count, type, rating)], Tomestones);
        check(Odd(9, 5, 3) is null && Odd(0, 5, 3) is null && Odd(5060, 1, 1) is null && Odd(3, 5, 2) is null && Odd(1, 500, 0) is null && Odd(5060, 1, 0, 400) is null && Odd(5060, 0, 0) is null && Odd(4551, 1, 0) is null && Odd(5060, 1, 0) is not null, "A cost was guessed.");
        var offers = ShopOffers.Index([book, book with { Shop = 9 }, potions, weapon, plain]); check(offers[Book].Length == 1 && offers[Sword].Length == 2, "The same exchange is kept twice.");
        // The order of the costs does not make another exchange. What comes first among the received items does, since the table is asked by it.
        var turned = Line(8, [(1601, 1, false), (1602, 1, false)], (35831, 1, 0), (2, 350, 2)); var shield = Line(9, [(1602, 1, false), (1601, 1, false)], (2, 350, 2), (35831, 1, 0)); var dearer = Line(10, [(1601, 1, false), (1602, 1, false)], (2, 351, 2), (35831, 1, 0));
        var sorted = ShopOffers.Index([weapon, turned, shield, dearer]); check(sorted.Count == 2 && sorted[Sword].Select(offer => offer.Shop).SequenceEqual([6u, 10u]) && sorted[Shield].Single().Shop == 9, "The index of the price lines changed.");
        check(ShopOffers.Read(1, [(4551, 1, false), (4551, 2, false)], [new(5060, 1, 0, 0)], Tomestones) is null && ShopOffers.Read(1, [(4551, 1, false), (4551, 1, true)], [new(5060, 1, 0, 0)], Tomestones) is not null &&
            ShopOffers.Read(1, [.. Enumerable.Range(4551, 5).Select(id => ((uint)id, 1u, false))], [new(5060, 1, 0, 0)], Tomestones) is null && ShopOffers.Read(1, [(0, 1, false)], [new(5060, 1, 0, 0)], Tomestones) is null, "A line with repeated or too many parts was kept.");

        ImmutableArray<ShopTrade> Look(CaptureEnvelope[] own, Action<ShopTradeTracker>? told = null, long at = 7000) { var tracker = new ShopTradeTracker(Second); foreach (var record in own) tracker.Changed(record); told?.Invoke(tracker); return tracker.Take(at, offers, Next); }
        // The purchase of the user's screenshot: the message only says that the book was received.
        var paid = Own(1, 5000, (Tome, 1200, 250)); var got = Own(2, 5000, (Book, 0, 1)); void Obtained(ShopTradeTracker tracker) => tracker.Told(Book, true, 5100);
        var one = Look([paid, got], Obtained); check(one is [{ Units: 1 } side] && side.Asset == Tome && side.Lead == paid.Id.ToString() && side.Sides.Length == 2 && side.Matches(paid) && !side.Matches(got) &&
            side.Build(paid, Flow()) is { IsValid: true, Flows: [{ Cause: FlowCause.ItemExchange, Kind: FlowKind.Conversion, IsOutflow: true, Quantity: 950 }] }, "Tomestones of a shop are not an exchange.");
        check(Look([paid, got], Obtained, 6000).IsEmpty, "An exchange did not wait for the messages.");
        check(Look([paid, got]) is { Length: 2 } both && both.Select(row => row.Asset).SequenceEqual([Tome, Book]) && both[1].Build(got, Flow()).Flows is [{ IsOutflow: false, Quantity: 1, Kind: FlowKind.Conversion }], "Without a message the received side is not explained.");
        // Several at once, and an item with several costs and results in three records.
        check(Look([Own(1, 5000, (Tome, 2850, 0)), Own(2, 5600, (Book, 0, 3))], Obtained) is [{ Units: 3 }] && Look([Own(1, 5000, (Poetics, 100, 80)), Own(2, 5000, (Potion, 1, 7))]) is [{ Units: 2 }, { Units: 2 }], "Several units are not one exchange.");
        CaptureEnvelope[] armed = [Own(1, 5000, (Tome, 400, 50)), Own(2, 5000, (Token, 1, 0)), Own(3, 5200, (Sword, 0, 1), (Shield, 0, 1))]; var whole = Look(armed);
        check(whole.Length == 4 && whole.All(row => row.Offer.Shop == 6 && row.Lead == armed[0].Id.ToString()) && whole.All(row => armed.Count(row.Matches) == 1), "The line that explains more did not win.");
        // Nothing is concluded from a part, another price, another time, or two lines that fit equally.
        check(Look([paid]).IsEmpty && Look([got]).IsEmpty && Look([Own(1, 5000, (Tome, 1200, 251)), got]).IsEmpty && Look([Own(1, 3900, (Tome, 1200, 250)), got]).IsEmpty && Look([Own(1, 5000, (Tome, 250, 1200)), got]).IsEmpty && Look([paid, Own(2, 5000, (Book, 0, 2))]).IsEmpty, "A change that is not in the price table became an exchange.");
        var rival = ShopOffers.Index([book, Line(8, [(52581, 1, false)], (1, 10, 2))]); var unsure = new ShopTradeTracker(Second); unsure.Changed(paid); unsure.Changed(got); unsure.Changed(Own(3, 5000, (Poetics, 20, 10))); check(unsure.Take(7000, rival, Next).IsEmpty, "One of two prices that both fit was chosen.");
        // A message that tells it better, on either side, leaves the whole exchange to that message.
        check(Look([paid, got], tracker => tracker.Told(Tome, false, 5000)).IsEmpty && Look([paid, got], tracker => tracker.Told(Book, false, 5000)).IsEmpty && Look([paid, got], tracker => tracker.Told(Book, false, 9000)).Length == 2, "A message of the game was ignored.");
        var again = new ShopTradeTracker(Second); foreach (var record in new[] { paid, got, Own(3, 5400, (Tome, 250, 0)), Own(4, 5500, (Tome, 2000, 1050)), Own(5, 5500, (Book, 1, 2)) }) again.Changed(record);
        var two = again.Take(7000, offers, Next); check(two.Length == 4 && two.Select(row => row.Quantity).Distinct().Count() == 4 && again.Take(7100, offers, Next).IsEmpty && again.Found == 2, "Two purchases were mixed or counted again.");
        var lost = new ShopTradeTracker(Second); lost.Changed(paid); lost.Reset(); lost.Changed(got); check(lost.Take(7000, offers, Next).IsEmpty, "A lost view still gave an exchange.");

        var original = one[0].Original(Session.Character);
        check(ReadEvidence.IsOriginal(original.ContractVersion) && ReadEvidence.IsClassification(ShopTrade.Version) && ReadEvidence.Read(original) is ShopTrade read && read.IsValid() && read.Matches(paid) && read.Sides.SequenceEqual(one[0].Sides) && ReadEvidence.Read(original with { ContractVersion = ItemMove.Contract }) is null, "The saved exchange cannot be read again.");
        check(!(one[0] with { Units = 2 }).IsValid() && !(one[0] with { Asset = Potion }).IsValid() && !(one[0] with { Quantity = got.Id.ToString() }).IsValid() && !(one[0] with { Sides = one[0].Sides.RemoveAt(1) }).IsValid() && !(one[0] with { Offer = potions }).IsValid(), "A false exchange is valid.");

        // Through the matcher, together with the message about the received item.
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope[] own, IReadEvidence[] proofs, CauseLog[] logs, long now = 8000) { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); foreach (var record in own) matcher.AddQuantity(record); foreach (var log in logs) check(matcher.AddLog(log), "The message was refused."); foreach (var proof in proofs) check(matcher.AddMove(proof), "The evidence was refused."); return matcher.Advance(now); }
        var message = new CauseLog(Next(), Guid.NewGuid(), 1232, CauseActor.Local, Book, 1, 0, At, 5100);
        check(Match([paid, got], [one[0]], [message]).SelectMany(row => row.Flows).Select(leg => (leg.Asset, leg.Cause)).ToHashSet().SetEquals([(Tome, FlowCause.ItemExchange), (Book, FlowCause.ItemObtained)]), "The exchange and the message hide each other.");
        check(Match([paid], [one[0]], []) is [{ ContractVersion: ShopTrade.Version }], "An exchange was not matched.");

        Learned(check, Next, Flow, Match); Used(check, Next, Flow, Match);
    }

    // Food shows its effect, a drink of a festival its cast, and a firework the timer until the next one.
    private static void Used(Action<bool, string> check, Func<ObservationId> next, Func<ObservationId> flow, Func<CaptureEnvelope[], IReadEvidence[], CauseLog[], long, ImmutableArray<CaptureEnvelope>> match)
    {
        var popcorn = Item(49240, true); var wine = Item(8214); var firework = Item(12042); var tonic = Item(846);
        UseWay? Way(uint id) => id switch { 49240 => UseWay.Read(844, 48, 702, 702, 0, 0), 8214 => UseWay.Read(2645, 0, 0, 0, 3, 10), 12042 => UseWay.Read(5136, 0, 0, 0, 0, 6), 846 => UseWay.Read(846, 49, 31, 31, 0, 300), 5333 => UseWay.Read(1, 48, 5, 5, 0, 0), _ => null };
        check(Way(49240) is { Effect: 48, Strength: 702, Shows: true } && Way(5333) is { Shows: false } && Way(8214) is { Effect: 0, Shows: true }, "How an item shows its use is not read.");
        ItemUseTracker Open(params UseEffect[] effects) { var tracker = new ItemUseTracker(Second); tracker.Effects(effects, 4000); return tracker; }
        ImmutableArray<ItemLearned> Lose(ItemUseTracker tracker, CaptureEnvelope record, float? elapsed = null, float total = 6) { tracker.Changed(record, Way, _ => elapsed is { } run ? (run, total) : null); check(tracker.Take(record.MonotonicTicks + 1200, next).IsEmpty, "A use did not wait for the messages."); return tracker.Take(record.MonotonicTicks + 1300, next); }
        var eaten = Own(20, 5000, (popcorn, 3, 2)); UseEffect Food(float time, uint param = 10702) => new(48, param, time);
        var fresh = Open(); fresh.Effects([Food(1800)], 5100); var found = Lose(fresh, eaten);
        check(found is [{ By: UsedBy.Effect } use] && use.Matches(eaten) && use.Build(eaten, flow()) is { IsValid: true, Flows: [{ Cause: FlowCause.ItemUse, IsOutflow: true, Quantity: 1, Confidence: Confidence.Estimated }] } && fresh is { Found: 1, Left: 1 } && fresh.TakeUnclear() == 0 && fresh.Take(9000, next).IsEmpty, "Eaten food is not named once.");
        var longer = Open(Food(900)); longer.Effects([Food(2699)], 5200); check(Lose(longer, eaten) is [{ By: UsedBy.Effect }], "More time for the same food is not its use.");
        var other = Open(Food(900, 55)); other.Effects([Food(1800)], 5200); check(Lose(other, eaten).Length == 1, "Another food than before is not its use."); var signed = Open(); signed.Effects([Food(-1800)], 5100); signed.Effects([Food(1799)], 5300); check(Lose(signed, eaten).Length == 1, "An effect that is not confirmed yet counts twice.");
        // What was there before, runs down, belongs to another food or to the plain one, or came at another time.
        var same = Open(Food(900)); same.Effects([Food(899)], 5000); var plain = Open(); plain.Effects([Food(1800, 702)], 5100); var wrong = Open(); wrong.Effects([Food(1800, 10703)], 5100); var far = Open(); far.Effects([Food(1800)], 7200); var first = new ItemUseTracker(Second); first.Effects([Food(1800)], 5100); var drug = Open(); drug.Effects([new(49, 10702, 30)], 5100); var reset = Open(); reset.Effects([Food(1800)], 4900); reset.Reset();
        check(new[] { same, plain, wrong, far, first, drug, reset }.All(tracker => Lose(tracker, eaten).IsEmpty), "Something else became a meal."); check(same.Take(8001, next).IsEmpty && same.TakeUnclear() == 49240 && same.TakeUnclear() == 0 && same.Found == 0, "An item without a sign is not reported once.");

        var drunk = Own(21, 5000, (wine, 9, 8)); var cast = Open(); for (var at = 2000; at <= 4900; at += 100) cast.Casting(8214, at); check(Lose(cast, drunk) is [{ By: UsedBy.Cast }], "A cast item is not its use.");
        var stopped = Open(); stopped.Casting(8214, 2900); var another = Open(); another.Casting(8215, 4900); another.Casting(0, 5000); check(Lose(stopped, drunk).IsEmpty && Lose(another, drunk).IsEmpty, "An old cast, or the one of another item, became a use.");
        var lit = Own(22, 5000, (firework, 690, 689)); check(Lose(Open(), lit, .3f) is [{ By: UsedBy.Recast }], "A firework is not its use.");
        check(Lose(Open(), lit).IsEmpty && Lose(Open(), lit, 3).IsEmpty && Lose(Open(), lit, .3f, 2.5f).IsEmpty && Lose(Open(), eaten, .3f).IsEmpty, "A timer that does not belong to the item became a use.");
        var strong = Open(); strong.Effects([new(49, 31, 30)], 5100); check(Lose(strong, Own(23, 5000, (tonic, 2, 1)), .2f, 300) is [{ By: UsedBy.Effect }], "Two signs of one use are not one use.");

        // A message says more. Two that left, or came, or are not used at all, say nothing.
        var heard = Open(); heard.Effects([Food(1800)], 5100); heard.Told(popcorn, 5600); var pair = Open(); pair.Effects([Food(1800)], 5100); var came = Open(); came.Effects([Food(1800)], 5100); var sword = Open(); sword.Casting(1601, 4900);
        check(Lose(heard, eaten).IsEmpty && Lose(pair, Own(20, 5000, (popcorn, 3, 1))).IsEmpty && Lose(came, Own(20, 5000, (popcorn, 3, 4))).IsEmpty && Lose(sword, Own(20, 5000, (Sword, 1, 0))).IsEmpty, "An item that was not used became a use.");
        var later = Own(24, 5900, (popcorn, 2, 1)); var twice = Open(); twice.Effects([Food(1800)], 5100); twice.Changed(eaten, Way, _ => null); twice.Changed(later, Way, _ => null); check(twice.Take(6400, next).IsEmpty && twice.Take(9500, next).IsEmpty, "It was guessed which of two items was eaten.");
        var both = Open(); both.Effects([Food(1800)], 5100); both.Effects([Food(3599)], 6000); both.Changed(eaten, Way, _ => null); both.Changed(later, Way, _ => null); check(both.Take(6400, next).Concat(both.Take(7300, next)).Select(row => row.Quantity).SequenceEqual([eaten.Id.ToString(), later.Id.ToString()]), "Two meals are not two uses.");

        var proof = found[0]; var original = proof.Original(Session.Character); check(ReadEvidence.Read(original) is ItemLearned read && read == proof && original.Evidence.Contains("\"By\":1") && !(proof with { By = UsedBy.Learned }).Original(Session.Character).Evidence.Contains("By") && !(proof with { By = (UsedBy)9 }).IsValid(), "How an item was used is not saved, or an older record would look different.");
        check(match([eaten], [proof], [], 7000) is [{ ContractVersion: ItemLearned.Version }], "A meal was not matched.");
    }

    private static void Learned(Action<bool, string> check, Func<ObservationId> next, Func<ObservationId> flow, Func<CaptureEnvelope[], IReadEvidence[], CauseLog[], long, ImmutableArray<CaptureEnvelope>> match)
    {
        var used = Own(10, 5000, (Book, 1, 0));
        ItemLearnedTracker Open(bool known = false) { var tracker = new ItemLearnedTracker(Second); tracker.Carried(Book.Id, known); return tracker; }
        var now = Open(); now.Changed(used); check(now.Waiting && now.Take(5100, _ => false, next).IsEmpty, "An item was used before anything became known.");
        var found = now.Take(6900, _ => true, next); check(found is [var use] && use.Matches(used) && use.Build(used, flow()) is { IsValid: true, Flows: [{ Cause: FlowCause.ItemUse, Kind: FlowKind.Expenditure, IsOutflow: true, Quantity: 1, Confidence: Confidence.Estimated }] } && !now.Waiting && now.Found == 1, "A used item is not named.");
        // Already known, never carried here, too late, two of them, or told by a message.
        ImmutableArray<ItemLearned> After(ItemLearnedTracker tracker, CaptureEnvelope record, long at = 6000, bool before = true) { tracker.Changed(record); if (before) tracker.Take(record.MonotonicTicks + 10, _ => false, next); return tracker.Take(at, _ => true, next); }
        var late = Open(); late.Changed(used); late.Take(7900, _ => false, next); var heard = Open(); heard.Told(Book, 5050);
        check(After(Open(true), used).IsEmpty && After(new(Second), used).IsEmpty && late.Take(8000, _ => true, next).IsEmpty && After(Open(), Own(10, 5000, (Book, 2, 0))).IsEmpty && After(Open(), Own(10, 5000, (Book, 0, 1))).IsEmpty && After(heard, used).IsEmpty, "Something else became the use of an item.");
        var twice = Open(); twice.Changed(Own(10, 5000, (Book, 2, 1))); check(After(twice, Own(11, 5500, (Book, 1, 0))).IsEmpty, "It was guessed which of two items was used.");
        var gone = Open(); gone.Reset(); check(After(gone, used).IsEmpty, "A lost view still gave a use.");
        // The state while it was carried counts, also when the same read already shows that it left.
        var order = Open(); order.Changed(used); order.Carried(Book.Id, true); check(order.Take(5200, _ => true, next).Length == 1, "The state after the use replaced the state before it.");

        var proof = found[0]; var original = proof.Original(Session.Character); check(ReadEvidence.Read(original) is ItemLearned read && read == proof && ReadEvidence.IsOriginal(original.ContractVersion) && ReadEvidence.IsClassification(ItemLearned.Version), "The saved use cannot be read again.");
        check(match([used], [proof], [], 7000) is [{ ContractVersion: ItemLearned.Version }], "A use was not matched.");
        // What an item teaches can become known after the record was settled. Only a record without an explanation waits for it.
        var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(used); check(matcher.Advance(7100).IsEmpty && matcher.Status.Unmatched == 1, "The record was not settled.");
        matcher.AddMove(proof); check(matcher.Advance(7700) is [{ ContractVersion: ItemLearned.Version }] && matcher.Status is { Matched: 1, Unmatched: 0 } && matcher.Advance(7800).IsEmpty, "A late use was not matched once.");
        var told = new CharacterCauseMatcher(Second); told.Begin(Session); told.AddQuantity(used); told.AddLog(new(next(), Guid.NewGuid(), Discard, CauseActor.Local, Book, 1, 0, At, 5000)); check(told.Advance(7100) is [{ Flows: [{ Cause: FlowCause.ItemDiscard }] }], "The message was not matched."); told.AddMove(proof); check(told.Advance(7700).IsEmpty, "A record that a message explained got a second reason.");
    }
    private static readonly uint Discard = CauseLogContracts.Expected.Keys.First(id => CauseLogContracts.Cause(id) == FlowCause.ItemDiscard && CauseLogContracts.HasQuantityParameter(id));
}
