using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

/// <summary>Messages that say why an item came or left, alone and beside a second message about the same item.</summary>
internal static class NamedItemChecks
{
    private const long Second = 1000; private const ulong Self = 9975;
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly DateTimeOffset At = new(2026, 12, 31, 3, 0, 0, TimeSpan.Zero);
    private static readonly AssetKey Fish = new(AssetNamespace.Item, 4870), Gil = new(AssetNamespace.Item, 1), Blade = new(AssetNamespace.Item, 1700), Shard = new(AssetNamespace.Item, 2);
    private static long made;
    private static CauseLog Log(uint id, AssetKey asset, long quantity, CauseActor actor = CauseActor.Unknown, long ticks = 5000) =>
        new(new(Session.Id, CauseLogContracts.LogSource, ++made), Guid.NewGuid(), id, actor, asset, quantity, 0, At, ticks, Place: new(132));
    private static CaptureEnvelope Record(AssetKey asset, long before, long after, int container = 0) => new(Session.Character, new(Session.Id, container >= 3000 ? CharacterArmouryProjector.Source : CharacterInventoryProjector.Source, ++made), At, 5000, "offline/v1", "synthetic",
        [new(new("character", Self, container), 1, false, true, [new(asset, "Item", CauseLogContracts.IsCurrency(asset), before, after)])], []);
    private static ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope quantity, params CauseLog[] logs)
    { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(quantity); foreach (var log in logs) if (!matcher.AddLog(log)) return []; return matcher.Advance(quantity.MonotonicTicks + 2 * Second); }
    private static bool Is(ImmutableArray<CaptureEnvelope> found, FlowCause cause) => found is [{ Flows: [var leg] }] && leg.Cause == cause;

    public static void Run(Action<bool, string> check)
    {
        foreach (var (id, cause, sign, counted) in new[] { (1851u, FlowCause.CompanyItemPut, -1, false), (1852u, FlowCause.CompanyItemPut, -1, true), (1854u, FlowCause.CompanyItemTaken, 1, false), (1855u, FlowCause.CompanyItemTaken, 1, true), (3512u, FlowCause.FishCaught, 1, false), (3559u, FlowCause.FishCaught, 1, true), (3576u, FlowCause.FishCaught, 1, false), (3577u, FlowCause.FishCaught, 1, true),
            (1415u, FlowCause.ServerBonus, 1, false), (1416u, FlowCause.ServerBonus, 1, true), (3988u, FlowCause.PrizeWon, 1, true), (10800u, FlowCause.PrizeWon, 1, true), (1238u, FlowCause.ItemUse, -1, false), (4591u, FlowCause.ItemUse, -1, false), (5841u, FlowCause.ItemUse, -1, true), (9489u, FlowCause.ItemUse, -1, true), (11255u, FlowCause.ItemUse, -1, true) })
        {
            var many = counted ? 3 : 1; var log = Log(id, Fish, many, CauseActor.Local);
            check(CauseLogContracts.Binding(id) is { Item: 0, WalletOnly: false, Gil: null } binding && binding.Quantity == (id is 3559 or 3577 ? 3 : counted ? 1 : null), "The count of a message is read elsewhere: " + id);
            check(Match(Record(Fish, 5, 5 + sign * many), log) is [{ Flows: [var leg] }] && leg.Cause == cause && leg.Quantity == many && leg.IsOutflow == sign < 0 && leg.Kind == (sign < 0 ? FlowKind.Expenditure : FlowKind.Acquisition) && leg.Confidence == Confidence.Estimated, "The item has another source: " + id);
            check(Match(Record(Fish, 5, 5 - sign * many), log).IsEmpty && Match(Record(Fish, 9, 9 + sign * (many + 1)), log).IsEmpty && Match(Record(Blade, 5, 5 + sign * many), log).IsEmpty && Match(Record(Fish, 5, 5 + sign * many), log with { Actor = CauseActor.Other }).IsEmpty && Match(Record(Fish, 5, 5 + sign * many), log with { MonotonicTicks = 3900 }).IsEmpty, "Another change got this source: " + id);
            check(!CauseLogContracts.IsValid(log with { Asset = Gil }) && !CauseLogContracts.IsValid(log with { Gil = 5 }) && !CauseLogContracts.IsValid(log with { Loot = true }) && (counted || !CauseLogContracts.IsValid(log with { Quantity = 2 })), "A damaged message is valid: " + id);
        }
        check(!CauseLogContracts.IsValid(Log(3512, Fish, 1)) && !CauseLogContracts.IsValid(Log(535, Fish, 1)) && CauseLogContracts.IsValid(Log(1851, Fish, 1)), "A catch of somebody else can be ours.");
        check(CauseLogContracts.TryQuantity(3988, 0, out var one) && one == 1 && CauseLogContracts.TryQuantity(10800, 4, out var four) && four == 4 && !CauseLogContracts.TryQuantity(1855, 0, out _) && !CauseLogContracts.TryQuantity(3988, -1, out _), "One prize is not one.");
        check(Is(Match(Record(Blade, 0, 1, 3500), Log(1854, Blade, 1)), FlowCause.CompanyItemTaken) && Is(Match(Record(Blade, 1, 0, 3500), Log(1851, Blade, 1)), FlowCause.CompanyItemPut) && Is(Match(Record(Shard, 9, 4, 2001), Log(1852, Shard, 5)), FlowCause.CompanyItemPut), "Gear or crystals of the company chest have no source.");

        // A second message that only says that the item came does not hide the reason, and never replaces it.
        CauseLog Came(long count) => Log(count > 1 ? 1233u : 1232u, Fish, count, CauseActor.Local);
        foreach (var id in new uint[] { 1854, 3512, 1415, 3988 }) foreach (var first in new[] { true, false })
        { var why = Log(id, Fish, 1, CauseActor.Local); var found = first ? Match(Record(Fish, 0, 1), why, Came(1)) : Match(Record(Fish, 0, 1), Came(1), why); check(Is(found, CauseLogContracts.Cause(id)), "Two messages about one item hide its reason: " + id); }
        check(Is(Match(Record(Fish, 5, 4), Log(535, Fish, 1, CauseActor.Local), Log(4591, Fish, 1)), FlowCause.ItemUse) && Is(Match(Record(Fish, 0, 1), Log(3512, Fish, 1, CauseActor.Local), Log(3576, Fish, 1, CauseActor.Local)), FlowCause.FishCaught), "Two messages that say the same hide each other.");
        check(Match(Record(Fish, 5, 4), Log(1851, Fish, 1), Log(535, Fish, 1, CauseActor.Local)).IsEmpty && Match(Record(Fish, 0, 1), Log(1854, Fish, 1), Log(3512, Fish, 1, CauseActor.Local)).IsEmpty && Match(Record(Fish, 0, 1), Log(3512, Fish, 1, CauseActor.Local), Log(3512, Fish, 1, CauseActor.Local)).IsEmpty, "One of two reasons was guessed.");

        // An exchange with both counts in the message.
        var trade = Log(1948, Fish, 3) with { CounterAsset = Blade, CounterQuantity = 1 }; var both = new CaptureEnvelope(Session.Character, new(Session.Id, CharacterInventoryProjector.Source, ++made), At, 5000, "offline/v1", "synthetic", [new(new("character", Self, 0), 1, false, true, [new(Fish, "Item", false, 5, 2), new(Blade, "Item", false, 0, 1)])], []);
        check(Match(both, trade) is [{ Flows.Length: 2 } pair] && pair.Flows.All(leg => leg.Cause == FlowCause.ItemExchange && leg.Kind == FlowKind.Conversion) && pair.Flows.Single(leg => leg.IsOutflow).Asset == Fish && Match(both, trade with { CounterQuantity = 2 }).IsEmpty, "An exchange has another direction or count.");
        // An item of a server bonus is not part of the gil of a duty.
        check(!MoneyBonusSet.IsMember(Log(1415, Fish, 1)) && MoneyBonusSet.IsMember(Log(1417, Gil, 200)), "An item became a part of a gil bonus.");
        // An opened item absorbs each message about its use once.
        var opened = new CharacterCauseMatcher(Second); opened.Begin(Session); var q = new CaptureEnvelope(Session.Character, new(Session.Id, CharacterInventoryProjector.Source, ++made), At, 5000, "offline/v1", "synthetic", [new(new("character", Self, 0), 1, false, true, [new(Fish, "Item", false, 5, 4), new(Blade, "Item", false, 0, 1)])], []);
        opened.AddQuantity(q); foreach (var asset in new[] { Fish, Blade }) opened.AddMove(new ItemOpened(new(Session.Id, CauseLogContracts.LogSource, ++made), Guid.NewGuid(), OpenedBy.Bag, [new(Fish, -1, q.Id.ToString()), new(Blade, 1, q.Id.ToString())], asset, q.Id.ToString(), At, 5000));
        opened.AddLog(Log(535, Fish, 1, CauseActor.Local)); opened.AddLog(Log(4591, Fish, 1)); var rows = opened.Advance(8000);
        check(rows.Length == 2 && rows.SelectMany(row => row.Flows).All(leg => leg.Cause == FlowCause.ItemOpened), "Two messages about the use hide an opened item.");
    }
}
