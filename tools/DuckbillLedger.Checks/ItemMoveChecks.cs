using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class ItemMoveChecks
{
    private const long Second = 1000; private const ulong Self = 9974, Keeper = 0xa1;
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly DateTimeOffset At = new(2026, 12, 30, 14, 0, 0, TimeSpan.Zero);
    private static AssetKey Item(uint id, bool hq = false) => new(AssetNamespace.Item, id, hq);
    private static readonly AssetKey Potion = Item(4551), Fine = Item(4551, true), Ore = Item(5111), Shard = Item(2), Sword = Item(1601);
    private static ObservationId Id(long sequence) => new(Session.Id, CauseLogContracts.LogSource, sequence);

    private static CaptureEnvelope Own(long sequence, long ticks, params (int Container, AssetKey Asset, long Before, long After)[] rows) =>
        new(Session.Character, new(Session.Id, rows[0].Container >= 3200 ? CharacterArmouryProjector.Source : CharacterInventoryProjector.Source, sequence), At, ticks, "offline/v1", "synthetic",
            [.. rows.GroupBy(row => row.Container).Select(group => new DomainUpdate(new("character", Self, group.Key), 1, false, true, [.. group.Select(row => new BalanceValue(row.Asset, "Item " + row.Asset.Id, CauseLogContracts.IsCurrency(row.Asset), row.Before, row.After))]))], []);
    private static StoreContents Held(int parts, params (AssetKey Asset, long Count)[] rows) => new(parts, rows.ToDictionary(row => row.Asset, row => row.Count));

    public static void Run(Action<bool, string> check)
    {
        long made = 0; ObservationId Next() => Id(++made);
        ItemMoveTracker Open(OwnStore store, ulong owner, params (AssetKey, long)[] rows) { var tracker = new ItemMoveTracker(store, Second); tracker.Observe(owner, Held(3, rows), 1000); return tracker; }
        ImmutableArray<ItemMove> After(ItemMoveTracker tracker, ulong owner, CaptureEnvelope own, long ticks, params (AssetKey, long)[] rows) { tracker.Observe(owner, Held(3, rows), ticks); tracker.Changed(own); return tracker.Take(ticks, Next); }

        // Both stores, both directions, crystals and gear from the armoury chest.
        foreach (var (store, owner, cause) in new[] { (OwnStore.Retainer, Keeper, FlowCause.RetainerItem), (OwnStore.Saddlebag, Self, FlowCause.SaddlebagItem) })
        {
            var given = Own(1, 5000, (0, Potion, 9, 4), (1, Potion, 2, 0)); var put = After(Open(store, owner, (Potion, 10)), owner, given, 5000, (Potion, 17));
            check(put is [var one] && one.IsValid() && one is { StoreBefore: 10, StoreAfter: 17 } && one.Build(given, new(Session.Id, CauseLogContracts.FlowSource, 1)) is { IsValid: true, Flows.Length: 2 } legs &&
                legs.Flows.All(leg => leg is { Kind: FlowKind.Transfer, IsOutflow: true, Confidence: Confidence.Estimated } && leg.Cause == cause) && legs.Flows.Sum(leg => leg.Quantity) == 7, "An item that was given away to an own store is not a move: " + store);
            var back = Own(1, 5000, (0, Fine, 0, 3)); check(After(Open(store, owner, (Fine, 3)), owner, back, 5000) is [{ StoreAfter: 0 } taken] && taken.Matches(back) && !(taken with { StoreAfter = 1 }).Matches(back), "An item that was taken back is not a move: " + store);
            check(After(Open(store, owner), owner, Own(1, 5000, (2001, Shard, 90, 50)), 5000, (Shard, 40)).Length == 1 && After(Open(store, owner), owner, Own(1, 5000, (3500, Sword, 1, 0)), 5000, (Sword, 1)).Length == 1, "Crystals or gear from the armoury chest are not a move: " + store);
        }
        // Many items at once, each with its own count, and one of them that has another reason.
        var many = After(Open(OwnStore.Retainer, Keeper, (Potion, 1)), Keeper, Own(1, 5000, (0, Potion, 5, 0), (0, Ore, 40, 0), (0, Sword, 2, 1)), 5000, (Potion, 6), (Ore, 40));
        check(many.Length == 2 && many.Select(move => move.Asset).ToHashSet().SetEquals([Potion, Ore]), "Several items at once were not told apart.");
        // The bags were read once for two steps, and the store later than the bags.
        var steps = Open(OwnStore.Retainer, Keeper, (Ore, 1)); steps.Observe(Keeper, Held(3, (Ore, 100)), 4800); check(After(steps, Keeper, Own(1, 5000, (0, Ore, 198, 0)), 4900, (Ore, 199)) is [{ StoreBefore: 1, StoreAfter: 199 }], "Two steps that were read once are lost.");
        var late = Open(OwnStore.Saddlebag, Self); late.Changed(Own(1, 5000, (0, Ore, 9, 0))); check(late.Take(5000, Next).IsEmpty && late.Observe(Self, Held(3, (Ore, 9)), 5900) && late.Take(5900, Next).Length == 1 && late.Take(5950, Next).IsEmpty, "The store was seen a moment later, and the move is lost or told twice.");
        var gone = Open(OwnStore.Saddlebag, Self); gone.Changed(Own(1, 5000, (0, Ore, 9, 0))); gone.Take(6300, Next); gone.Observe(Self, Held(3, (Ore, 9)), 6400); check(gone.Take(6400, Next).IsEmpty, "A record waited longer than the matcher does.");
        // One change of the store explains one record.
        var twice = Open(OwnStore.Retainer, Keeper); twice.Observe(Keeper, Held(3, (Ore, 5)), 5000); twice.Changed(Own(1, 5000, (0, Ore, 9, 4))); twice.Changed(Own(2, 5100, (0, Ore, 14, 9))); check(twice.Take(5100, Next).Length == 1, "One change of the store explained two records.");

        // Not a move: only one side, another count, quality or direction, another time, another store, or a bag that was loaded.
        var lost = Own(1, 5000, (0, Potion, 5, 0));
        check(After(Open(OwnStore.Retainer, Keeper), Keeper, lost, 5000).IsEmpty && After(Open(OwnStore.Retainer, Keeper), Keeper, lost, 5000, (Potion, 4)).IsEmpty && After(Open(OwnStore.Retainer, Keeper), Keeper, lost, 5000, (Fine, 5)).IsEmpty && After(Open(OwnStore.Retainer, Keeper, (Potion, 5)), Keeper, lost, 5000).IsEmpty, "Another change of the store became a move.");
        check(After(Open(OwnStore.Retainer, Keeper), Keeper, lost, 3400, (Potion, 5)).IsEmpty && After(Open(OwnStore.Retainer, Keeper), 0xb2, lost, 5000, (Potion, 5)).IsEmpty && After(Open(OwnStore.Retainer, Keeper), 0, lost, 5000, (Potion, 5)).IsEmpty, "Another time, another retainer or none became a move.");
        var loaded = new ItemMoveTracker(OwnStore.Saddlebag, Second); loaded.Observe(Self, null, 1000); check(After(loaded, Self, lost, 5000, (Potion, 5)).IsEmpty, "The first read of a store became a move.");
        var wider = new ItemMoveTracker(OwnStore.Saddlebag, Second); wider.Observe(Self, Held(3), 1000); wider.Observe(Self, Held(15, (Potion, 5)), 5000); wider.Changed(lost); check(wider.Take(5000, Next).IsEmpty, "A bag that was loaded later became a move.");
        check(After(Open(OwnStore.Retainer, Keeper), Keeper, Own(1, 5000, (0, Potion, 5, 0), (1, Potion, 0, 2)), 5000, (Potion, 3)).IsEmpty, "A stack that was also split became a move.");
        var row = Own(1, 5000, [.. Enumerable.Range(0, 65).Select(i => (0, Item((uint)(6000 + i)), 1L, 0L))]); check(After(Open(OwnStore.Retainer, Keeper), Keeper, row, 5000, [.. Enumerable.Range(0, 65).Select(i => (Item((uint)(6000 + i)), 1L))]).IsEmpty, "More items than can be matched were explained in part.");
        var first = Own(1, 5000, (0, Potion, 0, 5)); first = first with { Updates = [first.Updates[0] with { IsBaseline = true }] }; check(After(Open(OwnStore.Retainer, Keeper, (Potion, 5)), Keeper, first, 5000).IsEmpty, "The first read of the bags became a move.");

        // Saved and read again, and matched only with its own record.
        var move = new ItemMove(Id(900), Guid.NewGuid(), OwnStore.Saddlebag, Self, Potion, lost.Id.ToString(), 2, 7, At, 5000); var original = move.Original(Session.Character);
        check(ReadEvidence.Read(original) is ItemMove again && again == move && ReadEvidence.IsOriginal(original.ContractVersion) && ReadEvidence.Read(original with { ContractVersion = MarketListing.Contract }) is null, "The saved move cannot be read again.");
        check(move.Matches(lost) && !(move with { Owner = Keeper }).Matches(lost) && (move with { Store = OwnStore.Retainer, Owner = Keeper }).Matches(lost) && !move.Matches(lost with { Id = lost.Id with { Sequence = 2 } }), "A move fits another record, or the saddlebag of another character.");
        foreach (var bad in new[] { move with { StoreAfter = 2 }, move with { Owner = 0 }, move with { Asset = Item(1) }, move with { StoreBefore = -1 }, move with { Receipt = Guid.Empty }, move with { Store = (OwnStore)9 }, move with { Quantity = "" } }) check(!bad.IsValid(), "A damaged move is valid: " + bad);
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope quantity, IReadEvidence[] evidence, params CauseLog[] logs)
        { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(quantity); foreach (var value in evidence) check(matcher.AddMove(value), "The matcher refused a move."); foreach (var log in logs) matcher.AddLog(log); return matcher.Advance(quantity.MonotonicTicks + 2 * Second); }
        check(Match(lost, [move]) is [{ ContractVersion: ItemMove.Version, Flows: [{ Cause: FlowCause.SaddlebagItem, IsOutflow: true, Quantity: 5 }] }], "A move was not matched.");
        check(Match(lost, [move], new CauseLog(Id(901), Guid.NewGuid(), 720, CauseActor.Unknown, Potion, 5, 0, At, 5000)).IsEmpty && Match(lost, [move, move with { Id = Id(902), Receipt = Guid.NewGuid(), Store = OwnStore.Retainer, Owner = Keeper }]).IsEmpty, "A move won against another explanation of the same item.");
    }
}
