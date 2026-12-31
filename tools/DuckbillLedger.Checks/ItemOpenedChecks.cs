using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class ItemOpenedChecks
{
    private const long Second = 1000; private const ulong Self = 9976;
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly DateTimeOffset At = new(2026, 12, 31, 3, 0, 0, TimeSpan.Zero);
    private static AssetKey Item(uint id, bool hq = false) => new(AssetNamespace.Item, id, hq);
    private static readonly AssetKey Pack = Item(10128), Coffer = Item(38398), Lockbox = Item(31357), Locked = Item(17342), Voucher = Item(43564), Card = Item(9782), Ring = Item(1700), Sword = Item(1601), Potion = Item(4551), Seals = Item(20), Points = Item(29), Map = Item(6688), Key = new(AssetNamespace.EventItem, 2001087);
    private static readonly ImmutableDictionary<uint, ImmutableArray<Openable>> Known = Openables.Index([(Pack.Id, Openables.Read(2120, 0)!), (Coffer.Id, Openables.Read(29153, 0)!), (Voucher.Id, Openables.Read(41120, 10000)!), (10131, Openables.Read(3800, 100)!),
        .. Openables.Appraiser([Lockbox.Id, Locked.Id, 21803, 21803, 0], [1, 40, 1, 10, 5])]);
    private static readonly CapturePlace Town = new(132), Duty = new(920, 735, 1_798_000_000);

    private static CaptureEnvelope Own(long sequence, long ticks, params (AssetKey Asset, long Before, long After)[] rows) => Own(null, sequence, ticks, rows);
    private static CaptureEnvelope Own(CapturePlace? place, long sequence, long ticks, params (AssetKey Asset, long Before, long After)[] rows)
    {
        int Place(AssetKey asset) => asset.Namespace == AssetNamespace.EventItem ? 2004 : ItemNotice.IsWallet(asset) ? CharacterCurrencyProjector.WalletContainer(asset.Id) : asset == Sword ? 3500 : 0;
        var source = Place(rows[0].Asset) switch { 0 => CharacterInventoryProjector.Source, 2004 => CharacterKeyItemsProjector.Source, 3500 => CharacterArmouryProjector.Source, _ => CharacterCurrencyProjector.Source };
        return new(Session.Character, new(Session.Id, source, sequence), At.AddMilliseconds(ticks), ticks, "offline/v1", "synthetic", [.. rows.GroupBy(row => Place(row.Asset)).Select(group =>
            new DomainUpdate(new("character", Self, group.Key), 1, false, true, [.. group.Select(row => new BalanceValue(row.Asset, "Item " + row.Asset.Id, ItemNotice.IsWallet(row.Asset), row.Before, row.After))]))], []) { Place = place };
    }

    public static void Run(Action<bool, string> check)
    {
        long made = 0; ObservationId Next() => new(Session.Id, CauseLogContracts.LogSource, ++made); ObservationId Flow() => new(Session.Id, CauseLogContracts.FlowSource, ++made);
        // Only the kinds of use that give something. Everything else, and a payment without an amount, is not read.
        check(Known.Count == 7 && Known[21803].Length == 2 && Openables.Read(1013, 0) is null && Openables.Read(1058, 0) is null && Openables.Read(41120, 0) is null && Openables.Read(3800, 100) is { Wallets: [29], Amount: 100 } && Openables.Read(4647, 7) is { Pays: false, Count: 1 }, "An item that is not opened is taken for one.");
        check(!Openables.Appraiser([5, Lockbox.Id], [1, 0]).Any(), "An unknown line of the appraisers was read.");

        ImmutableArray<ItemOpened> Look(CaptureEnvelope[] own, Action<ItemOpenedTracker>? told = null, long at = 7000)
        { var tracker = new ItemOpenedTracker(Second); foreach (var record in own) tracker.Changed(record); told?.Invoke(tracker); return tracker.Take(at, Known, Next); }
        string Sides(ImmutableArray<ItemOpened> found) => string.Join(' ', found.Select(row => row.By + ":" + row.Asset.Id + (row.Sides[0].Asset == row.Asset ? "<" : ">")));

        // In one record, and with the result a moment later, before, or in the armoury.
        var used = Own(1, 5000, (Pack, 3, 2)); var card = Own(2, 5400, (Card, 0, 1)); var both = Own(1, 5000, (Pack, 3, 2), (Card, 0, 1));
        var whole = Look([both]); check(Sides(whole) == "Bag:10128< Bag:9782>" && whole.All(row => row.Matches(both) && row.Lead == both.Id.ToString()) && whole[0].Build(both, Flow()) is { IsValid: true, Flows: [{ Cause: FlowCause.ItemOpened, Kind: FlowKind.Conversion, IsOutflow: true, Quantity: 1, Confidence: Confidence.Estimated }] } &&
            whole[1].Build(both, Flow()).Flows is [{ Cause: FlowCause.ItemOpened, Kind: FlowKind.Conversion, IsOutflow: false, Quantity: 1 }], "An opened pack is not explained.");
        check(Look([both], at: 6400).IsEmpty && Look([both], at: 6500).Length == 2, "An opened pack did not wait for the shops and the messages.");
        check(Sides(Look([used, card])) == "Bag:10128< Bag:9782>" && Sides(Look([Own(2, 4800, (Card, 0, 1)), used])) == "Bag:10128< Bag:9782>" && Look([Own(2, 4700, (Card, 0, 1)), used]).IsEmpty && Look([used, Own(2, 6001, (Card, 0, 1))], at: 9000).IsEmpty, "The time between a pack and its card is wrong.");
        check(Sides(Look([Own(1, 5000, (Coffer, 1, 0)), Own(2, 5000, (Sword, 0, 1)), Own(3, 5200, (Ring, 0, 1), (Potion, 4, 7))])) == "Bag:38398< Bag:1601> Bag:1700> Bag:4551>", "A coffer with several items is not whole.");
        // Payments are exact, and only one of the own currencies.
        check(Sides(Look([Own(1, 5000, (Voucher, 1, 0)), Own(2, 5100, (Seals, 500, 10500))])) == "Bag:43564< Bag:20>" && Look([Own(1, 5000, (Voucher, 1, 0)), Own(2, 5100, (Seals, 500, 10499))]).IsEmpty && Look([Own(1, 5000, (Voucher, 1, 0)), Own(2, 5100, (Points, 0, 10000))]).IsEmpty && Look([Own(1, 5000, (Voucher, 1, 0)), card]).IsEmpty &&
            Sides(Look([Own(1, 5000, (Item(10131), 5, 4)), Own(2, 5100, (Points, 0, 100))])) == "Bag:10131< Bag:29>" && Look([used, Own(2, 5100, (Points, 0, 100))]).IsEmpty, "A payment was guessed.");

        // The message that the item was used changes nothing. A message about the result explains that side, except in the armoury.
        check(Sides(Look([both], t => t.Told(Pack, FlowCause.ItemUse, 5000))) == "Bag:10128< Bag:9782>" && Sides(Look([both], t => t.Told(Card, FlowCause.ItemObtained, 5100))) == "Bag:10128<" &&
            Sides(Look([Own(1, 5000, (Coffer, 1, 0)), Own(2, 5000, (Sword, 0, 1))], t => t.Told(Sword, FlowCause.ItemObtained, 5100))) == "Bag:38398< Bag:1601>", "A message about one side is not respected.");
        // Something else explains the box or the result: a move, a sale, an exchange, a hand-over.
        check(Look([both], t => t.Told(Pack, FlowCause.Unspecified, 5000)).IsEmpty && Look([both], t => t.Told(Pack, FlowCause.ItemDiscard, 5000)).IsEmpty && Look([both], t => t.Told(Card, FlowCause.MailReceived, 5000)).IsEmpty && Look([both], t => t.Told(Card, FlowCause.MailReceived, 8000)).Length == 2, "Another reason was ignored.");
        check(Look([used]).IsEmpty && Look([card]).IsEmpty && Look([Own(1, 5000, (Pack, 3, 1)), card]).IsEmpty && Look([Own(1, 5000, (Pack, 2, 3)), card]).IsEmpty && Look([Own(1, 5000, (Potion, 3, 2)), card]).IsEmpty && Look([Own(1, 5000, (Item(Pack.Id, true), 3, 2)), card]).IsEmpty, "An item that was not opened was explained.");
        check(Look([used, Own(2, 5000, (Sword, 0, 1)), Own(3, 5000, (Sword, 1, 0))]).IsEmpty, "An item that only moved became the result.");
        // Two at once: the one of the same record, or nobody.
        var other = Own(3, 5500, (Coffer, 1, 0)); check(Look([used, other, Own(4, 5600, (Card, 0, 1))]).IsEmpty, "It was guessed which of two items gave the card.");
        check(Look([both, other, Own(4, 5700, (Ring, 0, 1))]).IsEmpty, "A part of what two items gave was left out."); check(Look([Own(1, 5000, (Voucher, 1, 0)), Own(2, 5100, (Seals, 0, 10000)), Own(3, 5100, (Item(21), 0, 10000))]).IsEmpty, "One voucher paid twice.");
        check(Sides(Look([both, Own(3, 5500, (Coffer, 1, 0), (Ring, 0, 1))])) == "Bag:10128< Bag:9782> Bag:38398< Bag:1700>", "Two items that each have their own record were mixed.");
        var twice = new ItemOpenedTracker(Second); twice.Changed(both); check(twice.Take(7000, Known, Next).Length == 2 && twice.Take(7100, Known, Next).IsEmpty && twice is { Left: 1, Found: 1 }, "One pack was counted twice."); twice.Changed(used); twice.Reset(); twice.Changed(card); check(twice.Take(9000, Known, Next).IsEmpty, "A lost view still gave an opened item.");
        check(Look([Own(Duty, 1, 5000, (Pack, 3, 2), (Card, 0, 1))]).IsEmpty && Look([Own(Town, 1, 5000, (Pack, 3, 2), (Card, 0, 1))]).Length == 2, "In a duty anything can arrive, but it was taken from a pack.");

        // A person: exactly as many as the table says, and in a duty too.
        check(Sides(Look([Own(Duty, 1, 5000, (Lockbox, 9, 8), (Ring, 0, 1))])) == "Appraiser:31357< Appraiser:1700>" && Sides(Look([Own(1, 5000, (Locked, 41, 1), (Ring, 0, 1))])) == "Appraiser:17342< Appraiser:1700>" && Look([Own(1, 5000, (Locked, 41, 40), (Ring, 0, 1))]).IsEmpty && Look([Own(1, 5000, (Item(21803), 12, 7), (Ring, 0, 1))]).IsEmpty &&
            Look([Own(1, 5000, (Item(21803), 12, 2), (Ring, 0, 1))]).Length == 2, "The number that a person takes is not respected.");
        check(Look([Own(Duty, 1, 5000, (Lockbox, 9, 8), (Potion, 0, 1))], t => t.Told(Potion, FlowCause.ItemObtained, 5000)).IsEmpty, "A drop in a duty was taken from a lockbox.");
        // The message about what was in it is exact: what else arrived is not part of it, and it can come seconds later.
        var mixed = Own(Duty, 1, 5000, (Lockbox, 9, 8), (Ring, 0, 1), (Potion, 0, 1)); check(Look([mixed], t => { t.Appraised(Ring, 1, 5100); t.Told(Potion, FlowCause.ItemObtained, 5000); }) is [{ By: OpenedBy.Appraiser, Sides.Length: 2 } named] && named.Asset == Lockbox && named.Sides[1].Asset == Ring, "A drop was mixed with what was appraised.");
        ImmutableArray<ItemOpened> Slow(long after, params CaptureEnvelope[] more)
        { var tracker = new ItemOpenedTracker(Second); tracker.Changed(Own(Duty, 1, 5000, (Lockbox, 9, 8))); foreach (var record in more) tracker.Changed(record); if (!tracker.Take(6600, Known, Next).IsEmpty) return []; tracker.Changed(Own(Duty, 7, 5000 + after, (Ring, 0, 1))); tracker.Appraised(Ring, 1, 5050 + after); return tracker.Take(6600 + after, Known, Next); }
        check(Slow(8000) is [{ Sides.Length: 2 } late] && late.Asset == Lockbox && late.ObservedAt == At.AddSeconds(5) && Slow(8100).IsEmpty && Slow(4000, Own(Duty, 3, 5900, (Lockbox, 8, 7))).IsEmpty, "A late message was lost, waited too long, or was given to one of two.");
        check(Look([Own(1, 5000, (Lockbox, 9, 8)), Own(2, 9000, (Ring, 0, 1))], t => t.Appraised(Ring, 2, 9000), 12000).IsEmpty, "The message names another count.");

        // A map: the game names both sides.
        var read = Own(1, 5000, (Map, 1, 0)); var key = Own(2, 5000, (Key, 0, 1)); var maps = Look([read, key], t => t.Deciphered(Map, Key, 5100));
        check(Sides(maps) == "Map:6688< Map:2001087>" && maps[1].Matches(key) && maps[1].Build(key, Flow()) is { IsValid: true, Flows: [{ Cause: FlowCause.MapDeciphered, Kind: FlowKind.Conversion, Quantity: 1 }] } && Look([read, key]).IsEmpty && Look([read], t => t.Deciphered(Map, Key, 5100)).IsEmpty && Look([read, key], t => t.Deciphered(Map, Key, 6300), 9000).IsEmpty, "A deciphered map is wrong.");

        // Saved and read again. A changed copy is not valid.
        var saved = whole[0]; var original = saved.Original(Session.Character); check(ReadEvidence.Read(original) is ItemOpened again && again.Sides.SequenceEqual(saved.Sides) && again.Matches(both) && ReadEvidence.IsOriginal(original.ContractVersion) && ReadEvidence.IsClassification(ItemOpened.Version) && ReadEvidence.Read(original with { ContractVersion = ShopTrade.Contract }) is null, "The saved evidence cannot be read again.");
        ItemOpened With(params TradeSide[] sides) => saved with { Sides = [.. sides] }; var box = saved.Sides[0]; var gain = saved.Sides[1];
        check(!With(box).IsValid() && !With(gain, box).IsValid() && !With(box, gain with { Change = -1 }).IsValid() && !With(box with { Change = -2 }, gain).IsValid() && !With(box, gain, gain).IsValid() && !With(box, gain with { Asset = Item(1) }).IsValid() && !(saved with { By = OpenedBy.Map }).IsValid() && !(saved with { Asset = Potion }).IsValid() && !(saved with { Receipt = Guid.Empty }).IsValid(), "A false opening is valid.");

        Through(check, Next, saved, both, whole);
        Field(check, Next);
    }

    private static void Through(Action<bool, string> check, Func<ObservationId> next, ItemOpened box, CaptureEnvelope both, ImmutableArray<ItemOpened> whole)
    {
        CharacterCauseMatcher Matcher(CaptureEnvelope[] own, IReadEvidence[] proofs, params CauseLog[] logs)
        { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); foreach (var record in own) matcher.AddQuantity(record); foreach (var log in logs) check(matcher.AddLog(log), "The message was refused."); foreach (var proof in proofs) check(matcher.AddMove(proof), "The evidence was refused."); return matcher; }
        CauseLog Log(uint id, AssetKey asset, long ticks, long count = 1) => new(next(), Guid.NewGuid(), id, id is 7431 or 7433 ? CauseActor.Unknown : CauseActor.Local, asset, count, 0, At, ticks);
        string Causes(IEnumerable<CaptureEnvelope> found) => string.Join(' ', found.SelectMany(row => row.Flows).Select(leg => $"{leg.Asset.Id}:{leg.Cause}").Order(StringComparer.Ordinal));

        check(Causes(Matcher([both], [.. whole]).Advance(8000)) == "10128:ItemOpened 9782:ItemOpened", "An opened pack was not matched.");
        // With the message that it was used, and with the one about what arrived.
        check(Causes(Matcher([both], [.. whole], Log(535, Pack, 5000)).Advance(8000)) == "10128:ItemOpened 9782:ItemOpened" && Causes(Matcher([both], [box], Log(535, Pack, 5000), Log(1232, Card, 5100)).Advance(8000)) == "10128:ItemOpened 9782:ItemObtained", "The messages of the game and the opened pack hide each other.");
        check(Causes(Matcher([both], [], Log(535, Pack, 5000)).Advance(8000)) == "10128:ItemUse" && Causes(Matcher([both], [.. whole], Log(720, Pack, 5000)).Advance(8000)) == "", "A use without a result is lost, or a discarded item was opened.");

        // What a person found has a message with its own name, which says more than the plain one.
        var ring = Own(5, 5000, (Ring, 0, 1)); check(CauseLogContracts.IsValid(Log(7431, Ring, 5000)) && CauseLogContracts.IsValid(Log(7433, Potion, 5000, 3)) && !CauseLogContracts.IsValid(Log(7431, Ring, 5000, 2)) && !CauseLogContracts.IsValid(Log(7431, Ring, 5000) with { Actor = CauseActor.Other }) && !CauseLogContracts.IsValid(Log(ItemOpened.DecipherMessage, Map, 5000)), "The message about an appraised item is read wrong.");
        check(Causes(Matcher([ring], [], Log(7431, Ring, 5100)).Advance(8000)) == "1700:ItemAppraised" && Causes(Matcher([ring], [], Log(7431, Ring, 5100), Log(1232, Ring, 5100)).Advance(8000)) == "1700:ItemAppraised" && Causes(Matcher([ring], [], Log(1232, Ring, 5100), Log(7431, Ring, 5100)).Advance(8000)) == "1700:ItemAppraised" &&
            Causes(Matcher([ring], [], Log(1232, Ring, 5100), Log(750, Ring, 5100)).Advance(8000)) == "" && Causes(Matcher([Own(6, 5000, (Sword, 0, 1))], [], Log(7431, Sword, 5100)).Advance(8000)) == "1601:ItemAppraised", "Of two messages about one item the wrong one, or two plain ones, were used.");
        check(Matcher([ring], [], Log(7431, Ring, 5100)).Advance(8000)[0].Flows is [{ Kind: FlowKind.Conversion, IsOutflow: false, Confidence: Confidence.Estimated }], "An appraised item is counted as gained.");
        // The box left up to eight seconds earlier. Its record is explained late, once, and only if nothing else explained it.
        var left = Own(7, 5000, (Lockbox, 9, 8)); var gain = Own(8, 13000, (Ring, 0, 1)); var late = new ItemOpened(next(), Guid.NewGuid(), OpenedBy.Appraiser, [new(Lockbox, -1, left.Id.ToString()), new(Ring, 1, gain.Id.ToString())], Lockbox, left.Id.ToString(), left.ObservedAt, left.MonotonicTicks);
        var slow = Matcher([left], []); check(slow.Advance(7100).IsEmpty && slow.Advance(14000).IsEmpty, "The record was not settled."); slow.AddMove(late); check(Causes(slow.Advance(14600)) == "31357:ItemAppraised" && slow.Advance(14700).IsEmpty && slow.Status is { Matched: 1, Unmatched: 0 }, "A late message did not explain the box once.");
        var gone = Matcher([left], []); gone.Advance(7100); gone.Advance(16100); gone.AddMove(late); check(gone.Advance(16200).IsEmpty, "A record waits without end."); var thrown = Matcher([left], [], Log(720, Lockbox, 5000)); check(Causes(thrown.Advance(7100)) == "31357:ItemDiscard", "The discard is lost."); thrown.AddMove(late); check(thrown.Advance(8000).IsEmpty, "A discarded box was opened.");
    }

    // Coffers and enemies outside duties.
    private static void Field(Action<bool, string> check, Func<ObservationId> next)
    {
        CapturePlace field = new(956), far = new(957); CauseLog Item(AssetKey asset, long ticks, CapturePlace place, uint id = 1232, long count = 1) => new(next(), Guid.NewGuid(), id, CauseActor.Local, asset, count, 0, At, ticks, Place: place);
        string Says(CauseLog log) { check(CauseLogContracts.IsValid(log), "A released message is not valid."); return CauseLogContracts.Cause(log) switch { FlowCause.DutyLoot => "coffer", FlowCause.EnemyDrop => "enemy", FlowCause.ItemObtained => "-", var cause => cause.ToString() }; }
        string All(DutyLoot loot, long at, EnemyDrops? enemies = null) => string.Join(' ', loot.Release(at, false, enemies is null ? null : enemies.Near).Select(Says));

        // A coffer in the field: its items arrive within seconds of being opened.
        var loot = new DutyLoot(Second); loot.Here(field, false, 0); loot.Coffers([new(1, 0, false, [Ring, Card])], 1000); loot.Hold(Item(Ring, 5000, field)); loot.Coffers([new(1, 1, true, [Ring, Card])], 5200); loot.Hold(Item(Potion, 5200, field)); loot.Hold(Item(Ring, 5300, field)); loot.Hold(Item(Card, 8300, field)); check(All(loot, 9000) == "coffer - - -" && loot is { FieldCoffers: 1, FieldItems: 1, Inside: false } && loot.Steps == "", "A coffer in the field explains too much or nothing: ");
        loot.Coffers([new(1, 2, true, [Ring, Card])], 60_000); loot.Hold(Item(Card, 61_000, field)); check(All(loot, 62_000) == "coffer", "A coffer that gave its items later is not used.");
        // Gathering beside a coffer names itself. Another area, or minutes later, is not the coffer.
        loot.Coffers([new(2, 1, true, [Potion, Card])], 70_000); loot.Hold(Item(Potion, 70_100, field, 1049)); loot.Hold(Item(Card, 70_100, far)); check(All(loot, 71_000) == "- -", "Gathering, or another area, was a coffer."); loot.Here(far, false, 72_000); loot.Hold(Item(Potion, 72_100, far)); check(All(loot, 73_000) == "-", "A coffer counts in the next area.");
        // A treasure map: the items come after the fight, and through the loot list.
        var map = new DutyLoot(Second); map.Here(field, false, 0); map.Listed(Ring, 1); map.Hold(Item(Ring, 500, field)); check(All(map, 1100) == "-", "A loot list without a coffer counts."); map.Coffers([new(3, 1, true, [Card, Sword], true)], 2000); map.Listed(Potion, 2); map.Hold(Item(Card, 90_000, field)); map.Hold(Item(Potion, 91_000, field, 1233, 2)); map.Hold(Item(Potion, 92_000, field)); check(All(map, 93_000) == "coffer coffer -", "The coffer of a map did not last.");
        map.Coffers([new(4, 1, true, [Ring])], 303_000); map.Coffers([], 304_000); map.Hold(Item(Sword, 304_100, field)); check(All(map, 305_000) == "-", "The coffer of a map lasts without end.");

        // Enemies: seen alive, fought by the own party, and then fallen.
        var enemies = new EnemyDrops(Second); enemies.Seen([new(1, false, true), new(2, false, false), new(3, true, true), new(4, false, false)], 1000); check(!enemies.Near(1000) && enemies.Kills == 0, "An enemy that lay there already fell now.");
        enemies.Seen([new(1, false, true), new(2, true, false), new(3, true, true)], 2000); check(enemies.Kills == 0, "An enemy of others, or one that is gone, counts."); enemies.Seen([new(1, true, false), new(2, true, false)], 3000); enemies.Seen([new(1, true, true)], 3250);
        check(enemies.Kills == 1 && enemies.Near(2500) && enemies.Near(4500) && !enemies.Near(2499) && !enemies.Near(4501), "The moment of a fallen enemy is wrong."); enemies.Seen([new(5, false, false)], 6000); enemies.Seen([new(5, true, true)], 6250); check(enemies.Kills == 2, "One hit did not count.");
        var hunt = new DutyLoot(Second); hunt.Here(field, false, 0); hunt.Coffers([new(1, 1, true, [Ring])], 6000);
        hunt.Hold(Item(Potion, 6300, field)); hunt.Hold(Item(Ring, 6300, field)); hunt.Hold(Item(Card, 6300, field), busy: true); hunt.Hold(Item(Potion, 6300, field, 1050, 2)); hunt.Hold(Item(Potion, 9000, field)); check(All(hunt, 9500, enemies) == "enemy coffer - - -" && hunt.FieldItems == 2, "An enemy explains a coffer, a talk, gathering or a later moment.");
        var duty = new DutyLoot(Second); duty.Here(Duty, true, 0); duty.Hold(Item(Potion, 6300, Duty)); check(All(duty, 7000, enemies) == "-", "In a duty an enemy is named."); enemies.Reset(); check(!enemies.Near(6300), "A lost view still has enemies.");
        var drop = Item(Potion, 6300, field) with { Drop = true }; check(CauseLogContracts.IsValid(drop) && !CauseLogContracts.IsValid(drop with { Place = Duty }) && !CauseLogContracts.IsValid(drop with { Place = null }) && !CauseLogContracts.IsValid(drop with { Loot = true }) && !CauseLogContracts.IsValid(Item(Potion, 1, field, 1049) with { Drop = true }) && !CauseLogContracts.IsValid(Item(Potion, 1, field, 1049) with { Loot = true }) &&
            !JsonSerializer.Serialize(Item(Potion, 1, field)).Contains("Drop", StringComparison.Ordinal) && JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(drop))!.Drop, "A drop is claimed where none can be, or an older message changed.");
        var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(Own(9, 6300, (Potion, 0, 1))); matcher.AddLog(drop); check(matcher.Advance(9000) is [{ Flows: [{ Cause: FlowCause.EnemyDrop, Kind: FlowKind.Acquisition, Confidence: Confidence.Estimated }] }], "A drop was not matched.");
    }
}
