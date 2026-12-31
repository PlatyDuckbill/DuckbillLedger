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

        Learned(check, Next, Flow, Match);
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
