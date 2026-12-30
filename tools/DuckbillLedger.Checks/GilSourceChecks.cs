using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class GilSourceChecks
{
    private const long Second = 1000; private const ulong Self = 9974; private const uint Quest = 65541;
    private static readonly LedgerSession Session = new(Guid.NewGuid(), new(GameRegion.Korea, Self));
    private static readonly DateTimeOffset At = new(2026, 12, 30, 16, 0, 0, TimeSpan.Zero);
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Potion = new(AssetNamespace.Item, 4551), Ore = new(AssetNamespace.Item, 5111);
    private static long made;
    private static CauseLog Log(uint id, AssetKey asset, long quantity, long gil = 0, long ticks = 5000, CapturePlace? place = null, CauseActor actor = CauseActor.Unknown) =>
        new(new(Session.Id, CauseLogContracts.LogSource, ++made), Guid.NewGuid(), id, actor, asset, quantity, gil, At, ticks, Place: place ?? new(132));
    private static CaptureEnvelope Record(long gil, params (AssetKey Asset, long Before, long After)[] items)
    {
        var updates = new List<DomainUpdate>(); if (items.Length > 0) updates.Add(new(new("character", Self, 0), 1, false, true, [.. items.Select(item => new BalanceValue(item.Asset, "Item", false, item.Before, item.After))]));
        if (gil != 0) updates.Add(new(new("character", Self, 2000), 1, false, true, [new(Gil, "Gil", true, 100_000, 100_000 + gil)]));
        return new(Session.Character, new(Session.Id, CharacterInventoryProjector.Source, ++made), At, 5000, "offline/v1", "synthetic", [.. updates], []);
    }
    private static ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope quantity, params CauseLog[] logs)
    { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(Session); matcher.AddQuantity(quantity); foreach (var log in logs) if (!matcher.AddLog(log)) return []; return matcher.Advance(quantity.MonotonicTicks + 2 * Second); }

    public static void Run(Action<bool, string> check)
    {
        // A quest: its gil reward is the received amount, whichever message comes first.
        ImmutableArray<CauseLog> Told(CauseLog[] gil, (uint Id, long? Reward, long Ticks)[] quests, long at = 6000, bool all = false) { var tracker = new QuestGil(Second); foreach (var log in gil) tracker.Hold(log); foreach (var quest in quests) tracker.Completed(quest.Id, quest.Reward, quest.Ticks); return tracker.Release(at, all); }
        var paid = Log(1605, Gil, 289);
        check(Told([paid], [(Quest, 289, 5200)]) is [{ Quest: Quest } after] && CauseLogContracts.IsValid(after) && CauseLogContracts.Cause(after) == FlowCause.QuestGil && Told([paid], [(Quest, 289, 4800)]) is [{ Quest: Quest }], "The gil of a quest is not named.");
        var named = paid with { Quest = Quest };
        check(Match(Record(289), named) is [{ Flows: [{ Cause: FlowCause.QuestGil, Kind: FlowKind.Acquisition, Quantity: 289, Confidence: Confidence.Estimated }] }], "The reward of a quest is not an income.");
        check(Told([paid], [(Quest, 290, 5000)]) is [{ Quest: 0 }] && Told([paid], [(Quest, null, 5000)]) is [{ Quest: 0 }] && Told([paid], [(Quest, 289, 3900)]) is [{ Quest: 0 }] && Told([paid], [(12, 289, 5000)]) is [{ Quest: 0 }] && Told([paid], []) is [{ Quest: 0 }], "Other gil became the reward of a quest.");
        check(Told([paid], [(Quest, 289, 5000)], 5900).IsEmpty && Told([paid], [(Quest, 289, 5000)], 5100, true) is [{ Quest: Quest }], "The gil does not wait for the message of the quest, or is lost when the view is left.");
        check(Told([paid, Log(1605, Gil, 289, ticks: 5100)], [(Quest, 289, 5000)]) is [{ Quest: Quest }] && Told([paid, Log(1605, Gil, 289, ticks: 5100)], [(Quest, 289, 5000)], 6200).Count(log => log.Quest > 0) == 1, "One quest paid twice.");
        check(Told([paid, Log(1605, Gil, 500, ticks: 5100)], [(Quest, 289, 5000), (Quest + 1, 500, 5100)], 6200).Select(log => log.Quest).SequenceEqual([Quest, Quest + 1]), "Two quests are mixed up.");
        foreach (var bad in new[] { named with { Quest = 5 }, named with { LogId = 28 }, named with { Place = new(1036, 4) } }) check(!CauseLogContracts.IsValid(bad), "A damaged quest is valid: " + bad);
        check(!JsonSerializer.Serialize(paid).Contains("Quest", StringComparison.Ordinal) && JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(named)) == named, "The saved message is another one.");

        // Messages that name what the gil was for, each with its direction.
        foreach (var (id, cause, sign) in new[] { (675u, FlowCause.MailReceived, 1), (673u, FlowCause.MailSent, -1), (1417u, FlowCause.ServerBonus, 1), (1853u, FlowCause.CompanyChestPut, -1), (1856u, FlowCause.CompanyChestTaken, 1), (4590u, FlowCause.GilSpent, -1), (6080u, FlowCause.GilSpent, -1), (10106u, FlowCause.RepairReward, 1), (10923u, FlowCause.Received, 1) })
        {
            var log = Log(id, Gil, 700); check(CauseLogContracts.Binding(id) is { WalletOnly: true, Quantity: 0 } && CauseLogContracts.TryQuantity(id, 700, out var count) && count == 700, "The amount is read elsewhere: " + id);
            check(Match(Record(700 * sign), log) is [{ Flows: [var leg] }] && leg.Cause == cause && leg.IsOutflow == sign < 0 && leg.Kind == (sign < 0 ? FlowKind.Expenditure : FlowKind.Acquisition) && leg.Quantity == 700, "The gil has another source: " + id);
            check(Match(Record(-700 * sign), log).IsEmpty && Match(Record(701 * sign), log).IsEmpty && Match(Record(700 * sign), log with { Asset = Potion }).IsEmpty && Match(Record(700 * sign), log with { Actor = CauseActor.Other }).IsEmpty, "Another change got this source: " + id);
        }
        // An item on one side and gil on the other.
        foreach (var (id, cause, sign) in new[] { (1689u, FlowCause.NpcPurchase, 1), (6043u, FlowCause.MannequinPurchase, 1), (7993u, FlowCause.Donation, -1) })
            check(CauseLogContracts.Binding(id) is { Quantity: 1, Gil: 2 } && Match(Record(-900 * sign, (Potion, 5, 5 + 3 * sign)), Log(id, Potion, 3, 900)) is [{ Flows.Length: 2 } both] && both.Flows.All(leg => leg.Cause == cause) && both.Flows.Single(leg => leg.Asset == Gil).IsOutflow == sign > 0 &&
                Match(Record(-900 * sign, (Potion, 5, 5 + 2 * sign)), Log(id, Potion, 3, 900)).IsEmpty && Match(Record(-900 * sign, (Potion, 5, 5 + 3 * sign)), Log(id, Potion, 3, 0)).IsEmpty, "An item for gil has another source: " + id);

        // Gil and an item at once, and a trade in both directions. The same item twice stays unclear.
        CauseLog Item(uint id, AssetKey asset, long count) => Log(id, asset, count, actor: CauseActor.Local);
        check(Match(Record(289, (Potion, 0, 2)), named, Item(1233, Potion, 2)) is { Length: 2 } rewards && rewards.SelectMany(row => row.Flows).Select(leg => leg.Cause).ToHashSet().SetEquals([FlowCause.QuestGil, FlowCause.ItemObtained]), "Gil and an item of one moment hide each other.");
        check(Match(Record(-400, (Potion, 0, 2), (Ore, 9, 4)), Log(10921, Gil, 400), Log(10922, Potion, 2), Log(10920, Ore, 5)) is { Length: 3 } trade && trade.SelectMany(row => row.Flows).Select(leg => leg.Cause).ToHashSet().SetEquals([FlowCause.ItemHandedOver, FlowCause.Received]), "The two sides of a trade hide each other.");
        check(Match(Record(289, (Potion, 0, 2)), named, Item(1233, Potion, 2), Item(1233, Potion, 2)).IsEmpty && Match(Record(289, (Potion, 5, 3)), named, Log(720, Potion, 2)).IsEmpty, "Unclear or unrelated messages were taken together.");
        check(MoneyBonusSet.Matches(Record(1200), [Log(1417, Gil, 200), Log(2246, Gil, 1000, place: new(1036, 4), actor: CauseActor.Local)]), "The server bonus hides the bonus of a duty.");
    }
}
