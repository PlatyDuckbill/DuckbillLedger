using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class DutyLootChecks
{
    public static void Run(Action<bool, string> check)
    {
        const long Second = 1000; AssetKey robe = new(AssetNamespace.Item, 5000), fine = new(AssetNamespace.Item, 5000, true), card = new(AssetNamespace.Item, 9780);
        CapturePlace duty = new(1036, 4, 1_798_000_000), town = new(132); var loot = new DutyLoot(Second);
        loot.Listed(robe, 1); check(!loot.Take(robe, 1), "A list outside a duty counts.");
        loot.Here(duty, false, 0); loot.Listed(robe, 2); loot.Listed(card, 3); check(!loot.Take(fine, 1) && !loot.Take(robe, 3) && loot.Take(robe, 1) && loot.Take(robe, 1) && !loot.Take(robe, 1) && loot.Take(card, 3) && !loot.Take(card, 1), "A listed item counts for another quality, twice, or not at all.");
        loot.Listed(robe, 1); loot.Here(duty with { Territory = 1037 }, true, 10); loot.Here(null, true, 11); check(loot.Take(robe, 1), "The list ended inside the duty.");
        loot.Listed(robe, 1); loot.Here(duty with { Entered = duty.Entered + 900 }, true, 20); check(!loot.Take(robe, 1), "The list of an earlier stay counts.");
        loot.Listed(robe, 1); loot.Here(town, false, 30); check(!loot.Take(robe, 1), "The list counts after the duty.");
        // The report: numbers and seconds of the last duty, also after leaving, and never without end.
        var seen = new DutyLoot(Second); seen.Message(1254, 5); check(seen.Steps == "", "Messages outside a duty are kept."); seen.Here(duty, false, 1000); seen.Here(duty, true, 2000); seen.Message(1254, 62_500); seen.Message(1254, 62_600); seen.Message(1232, 65_000); seen.Changed(65_100); seen.Here(duty, false, 90_000); seen.Here(town, false, 99_000); seen.Message(750, 99_500);
        check(seen.Steps == "S@1.0 1254x2@61.5 1232@64.0 Q@64.1 E@89.0", "The steps of a duty are other than what happened: " + seen.Steps);
        for (var i = 0; i < 2; i++) seen.Here(duty with { Entered = 1_799_000_000 }, true, 200_000); check(seen.Steps == "S@0.0", "Another duty kept the old steps."); for (var i = 0; i < 900; i++) seen.Message(1u + (uint)(i % 2), 200_000 + i * 5000L); check(seen.Steps.Split(' ').Length == 90, "The steps grow without end.");

        // A trial of the user on 2026-12-30: the card came with the completion, two pieces from the coffer, and the messages a moment before the rest was seen.
        var trial = new DutyLoot(Second); AssetKey ring = new(AssetNamespace.Item, 7001), horn = new(AssetNamespace.Item, 7002); var told = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9973)); long number = 0;
        CauseLog Item(AssetKey asset, long ticks, CapturePlace? place, long count = 1) => new(new(told.Id, CauseLogContracts.LogSource, ++number), Guid.NewGuid(), count == 1 ? 1232u : 1233u, CauseActor.Local, asset, count, 0, DateTimeOffset.UnixEpoch.AddYears(56), ticks, Place: place);
        string Says(CauseLog log) => log.Loot && log.Finish ? "both" : log.Loot ? "coffer" : log.Finish ? "finish" : "-";
        trial.Coffers([new(9, 2, true, [ring])], 0); trial.Finished(0); trial.Here(duty, true, 0); check(!trial.Take(ring, 1) && trial.Steps == "S@0.0", "A coffer or a completion before the duty counts.");
        trial.Coffers([new(1, 0, false, [ring, horn])], 6000); trial.Hold(Item(card, 6500, duty)); check(trial.Waiting && trial.Release(6900).IsEmpty, "A message did not wait."); trial.Finished(6510); trial.Here(duty, false, 6510);
        check(trial.Release(7000) is [{ LogId: 1232 } first] && Says(first) == "finish" && !trial.Waiting && CauseLogContracts.IsValid(first) && CauseLogContracts.Cause(first) == FlowCause.DutyFinish, "An item received with the completion is not kept as that.");
        trial.Hold(Item(ring, 10_200, duty)); trial.Hold(Item(horn, 10_200, duty, 3)); trial.Coffers([new(1, 1, true, [ring, horn]), new(2, 0, false, [card])], 10_300); trial.Hold(Item(card, 10_400, duty)); trial.Hold(Item(ring, 10_450, duty));
        check(string.Join(' ', trial.Release(11_000).Select(Says)) == "coffer coffer - -", "An opened coffer explains another item, a closed one, or one item twice.");
        check(trial.Steps == "S@0.0 C0n2@6.0 F@6.5 E@6.5 C1n2@10.3 C0n1@10.3", "Coffers or the completion are missing in the steps: " + trial.Steps);
        trial.Coffers([new(1, 2, true, [ring, horn]), new(2, 1, true, [card, card])], 12_000); trial.Coffers([new(2, 1, true, [])], 12_100); trial.Coffers([new(2, 1, true, [card, card])], 12_200); trial.Listed(card, 1);
        check(!trial.Take(ring, 1) && trial.Take(card, 1) && trial.Take(card, 1) && !trial.Take(card, 1), "Two of the same item in one coffer, or one that is also on the loot list, are not counted as often as they are there.");
        // The coffer wins at the moment of completion. Later, earlier, or in another stay it is not the completion.
        CapturePlace next = duty with { Entered = duty.Entered + 60 }; trial.Here(next, true, 20_000); trial.Coffers([new(1, 1, true, [ring])], 20_100); foreach (var (asset, at2) in new[] { (horn, 29_400L), (ring, 30_000), (card, 30_400), (robe, 30_700) }) trial.Hold(Item(asset, at2, next)); trial.Finished(30_000); trial.Finished(30_900);
        trial.Hold(Item(card, 30_200, duty)); check(string.Join(' ', trial.Release(30_900, true).Select(Says)) == "- coffer finish - -" && !trial.Waiting, "The completion explains a coffer, another moment or another stay.");
        trial.Hold(Item(card, 30_950, next)); trial.Here(town, false, 40_000); check(trial.Release(41_000) is [var late] && Says(late) == "-", "A message was lost, or belongs to a duty that was left."); trial.Hold(Item(card, 42_000, town)); trial.Reset(); check(!trial.Waiting && !trial.Inside, "Messages stay after a reset.");

        // Two items of one coffer arrive in one record, each with its own message.
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9972)); var at = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero); long logs = 0;
        CauseLog Log(uint id, AssetKey asset, bool from, CapturePlace? place, CauseActor actor = CauseActor.Local, long count = 1) => new(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), id, actor, asset, count, 0, at, 10 * Second, Place: place, Loot: from);
        CaptureEnvelope Gained(string source, int container, params AssetKey[] assets) => new(session.Character, new(session.Id, source, 1), at, 10 * Second, "offline/v1", "synthetic",
            [new(new("character", 9972, container), 1, false, true, [.. assets.Select(asset => new BalanceValue(asset, "x", false, 0, 1))])], []);
        CaptureEnvelope[] Match(CaptureEnvelope quantity, params CauseLog[] messages)
        { var matcher = new CharacterCauseMatcher(Second); matcher.Begin(session); foreach (var message in messages) matcher.AddLog(message); matcher.AddQuantity(quantity); return [.. matcher.Advance(13 * Second)]; }
        var both = Match(Gained(CharacterInventoryProjector.Source, 0, robe, card), Log(1232, robe, true, duty), Log(1232, card, false, duty));
        check(both.Length == 2 && both.SelectMany(made => made.Flows).Select(leg => (leg.Asset, leg.Cause, leg.Kind, leg.Confidence)).ToHashSet().SetEquals([(robe, FlowCause.DutyLoot, FlowKind.Acquisition, Confidence.Estimated), (card, FlowCause.ItemObtained, FlowKind.Acquisition, Confidence.Estimated)]), "Two items gained together lost their own sources.");
        check(Match(Gained(CharacterInventoryProjector.Source, 0, robe), Log(1232, robe, true, duty), Log(1232, robe, true, duty)).Length == 0, "Two messages explain one item.");
        check(Match(Gained(CharacterArmouryProjector.Source, 3500, robe), Log(1232, robe, true, duty)) is [{ Flows: [{ Cause: FlowCause.DutyLoot }] }] && Match(Gained(CharacterArmouryProjector.Source, 3500, robe), Log(1232, robe, false, duty)).Length == 0, "Equipment from a coffer that goes to the armoury has no source.");
        check(!CauseLogContracts.IsValid(Log(1232, robe, true, town)) && !CauseLogContracts.IsValid(Log(1232, robe, true, null)) && !CauseLogContracts.IsValid(Log(535, robe, true, duty)) && !CauseLogContracts.IsValid(Log(1232, robe, true, duty, CauseActor.Other)) && !CauseLogContracts.IsValid(Log(1232, robe, true, duty, CauseActor.Unknown)) &&
            CauseLogContracts.IsValid(Log(1233, card, true, duty, count: 3)) && !CauseLogContracts.IsValid(Log(DutyLoot.ListMessage, robe, false, duty)), "A coffer is claimed without a duty, without the own character, or by another message.");
        var done = Log(1232, card, false, duty) with { Finish = true };
        check(Match(Gained(CharacterInventoryProjector.Source, 0, card), done) is [{ Flows: [{ Cause: FlowCause.DutyFinish, Kind: FlowKind.Acquisition, Confidence: Confidence.Estimated }] }] && Match(Gained(CharacterArmouryProjector.Source, 3500, robe), Log(1232, robe, false, duty) with { Finish = true }) is [{ Flows: [{ Cause: FlowCause.DutyFinish }] }] &&
            !CauseLogContracts.IsValid(done with { Loot = true }) && !CauseLogContracts.IsValid(done with { Place = town }) && !CauseLogContracts.IsValid(Log(535, card, false, duty) with { Finish = true }) && !JsonSerializer.Serialize(Log(750, robe, false, duty)).Contains("Finish", StringComparison.Ordinal), "The completion explains nothing, or too much.");
        // Records of older versions keep the source that they were saved with.
        var old = Log(750, robe, false, duty); check(CauseLogContracts.Cause(old) == FlowCause.ItemObtained && !JsonSerializer.Serialize(old).Contains("Loot", StringComparison.Ordinal) && JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(old with { Loot = true }))!.Loot, "An older message changed.");
    }
}
