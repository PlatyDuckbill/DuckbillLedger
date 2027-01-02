using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>The reward of a duty that arrives in one read: a card and the gil of one or several notifications.
/// Seen on 2027-01-02 as one line without a source. Artifact-only synthetic values.</summary>
internal static class DutyRewardScenarios
{
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1), Card = new(AssetNamespace.Item, 9777), Ring = new(AssetNamespace.Item, 4551);
    private static readonly CapturePlace Duty = new(1036, 4);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9941); var session = new LedgerSession(Guid.NewGuid(), character);
        LedgerDomain wallet = new("character", character.ContentId, 2000), bag = new("character", character.ContentId, 0);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-20); var number = 0L;
        long Mono(double second) => 1000L * frequency + (long)(second * frequency);
        CauseLog Said(uint id, AssetKey asset, long count, double second = 10) => new(new(session.Id, CauseLogContracts.LogSource, ++number), Guid.NewGuid(), id, CauseActor.Local, asset, count, 0, start.AddSeconds(second), Mono(second), Place: Duty);
        CaptureEnvelope Read(long gil, params (AssetKey Asset, int Count)[] items) => new(character, new(session.Id, CharacterInventoryProjector.Source, 2), start.AddSeconds(10), Mono(10), "offline-duty/v1", "synthetic",
            [.. gil == 0 ? [] : new DomainUpdate[] { new(wallet, 1, false, true, [new(Gil, "Gil", true, 1000, 1000 + gil)]) }, new(bag, 1, false, true, [.. items.Select(i => new BalanceValue(i.Asset, "Item", false, 0, i.Count))])],
            [.. gil == 0 ? [] : new FlowLeg[] { new(wallet, Gil, "Gil", true, FlowKind.Unknown, gil, Confidence.Unclassified, true, "synthetic", false) }, .. items.Select(i => new FlowLeg(bag, i.Asset, "Item", false, FlowKind.Unknown, i.Count, Confidence.Unclassified, true, "synthetic", false))], Place: Duty);
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope read, params CauseLog[] logs)
        {
            var matcher = new CharacterCauseMatcher(frequency); matcher.Begin(session); foreach (var log in logs) matcher.AddLog(log); matcher.AddQuantity(read);
            var found = matcher.Advance(Mono(12)); check(matcher.Advance(Mono(16)).IsEmpty, "A reward was explained twice."); return found;
        }

        var cases = new (string Name, CaptureEnvelope Read, CauseLog[] Logs)[]
        {
            ("two bonuses and a card", Read(14400, (Card, 1)), [Said(2246, Gil, 7200), Said(2244, Gil, 7200), Said(1232, Card, 1) with { Finish = true }]),
            ("bonus, duty gil and a card", Read(16800, (Card, 1)), [Said(1232, Card, 1), Said(1258, Gil, 4800), Said(2246, Gil, 12000)]),
            ("two bonuses and two items", Read(14400, (Card, 1), (Ring, 2)), [Said(2246, Gil, 7200), Said(1232, Card, 1) with { Finish = true }, Said(2244, Gil, 7200), Said(1233, Ring, 2) with { Loot = true }]),
            ("one bonus and a card", Read(12000, (Card, 1)), [Said(2246, Gil, 12000), Said(1232, Card, 1) with { Finish = true }]),
            ("role bonus and a card", Read(2400, (Card, 1)), [Said(1232, Card, 1), Said(2244, Gil, 2400)]),
            ("first time bonus and a card", Read(900, (Card, 1)), [Said(1232, Card, 1), Said(2163, Gil, 900)]),
        };
        foreach (var (name, read, logs) in cases)
        {
            foreach (var order in new[] { logs, [.. logs.Reverse()] })
            {
                var found = Match(read, order); var legs = found.SelectMany(value => value.Flows).ToArray();
                check(legs.Length == logs.Length && logs.All(log => legs.Count(leg => leg.CauseObservation == log.Id.ToString() && leg.Asset == log.Asset && leg.Quantity == log.Quantity && leg.Cause == CauseLogContracts.Cause(log) && leg.Confidence == Confidence.Estimated) == 1) &&
                    (legs.Count(leg => leg.Asset == Gil) < 2 || MoneyBonusSet.IsSet(found[0].ContractVersion)), "The gil and the items did not keep their own notifications: " + name);
            }
            // The writer proves every part again from the saved originals, in the order in which they are found.
            var path = Path.Combine(root, "duty-reward", name.Replace(' ', '-').Replace(",", ""), "ledger.db"); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(10));
            await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline); var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
            async Task Save(params CaptureEnvelope[] values) { foreach (var value in values) if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Reward fixture admission failed."); await writer.FlushAsync(); }
            var total = logs.Where(log => log.Asset == Gil).Sum(log => log.Quantity);
            await Save([new(character, new(session.Id, CharacterInventoryProjector.Source, 1), start, Mono(0), "offline-duty/v1", "synthetic", [new(wallet, 1, true, true, [new(Gil, "Gil", true, null, 1000)]), new(bag, 1, true, true, [new(Card, "Item", false, null, 0), new(Ring, "Item", false, null, 0)])], [], Place: Duty),
                .. logs.Select(log => new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], [])), read]);
            check((await reader.MoneyFlowAsync(range)).UnresolvedIn == total, "The reward has a source before it was found: " + name);
            await Save([.. Match(read, logs)]); var money = await reader.MoneyFlowAsync(range);
            check(money.UnresolvedIn == 0 && money.Income(true) == total && money.LastBalance == 1000 + total && logs.Where(log => log.Asset == Gil).All(log => money.Sources.Single(row => row.Cause == CauseLogContracts.Cause(log)).EstimatedIncome == log.Quantity), "The saved gil of the reward is wrong: " + name);
            var row = (await reader.ActivitiesAsync(new(range))).Items.Single(item => item.Amounts.Any(amount => amount.Asset == Card && amount.Change == 1));
            check(!row.HasGap && logs.Select(CauseLogContracts.Cause).Distinct().Order().SequenceEqual(row.Causes) && logs.Where(log => log.Asset != Gil).All(log => row.ItemCauses[log.Asset] == CauseLogContracts.Cause(log)) &&
                row.Amounts.Single(amount => amount.Asset == Gil).Change == total, "The row does not name the gil and the items: " + name);
            await Save([.. Match(read, logs).Select((value, i) => value with { Id = value.Id with { Sequence = 90 + i } })]);
            check((await reader.MoneyFlowAsync(range)).Income(true) == total, "A repeated reward was counted again: " + name);
        }

        // Whatever could also explain the gil, or cannot be told apart, still leaves everything without a source.
        CauseLog roulette = Said(2246, Gil, 7200), role = Said(2244, Gil, 7200), card = Said(1232, Card, 1);
        foreach (var (name, read, logs) in new (string, CaptureEnvelope, CauseLog[])[]
        {
            ("another sum", Read(14401, (Card, 1)), [roulette, role]), ("the same message twice", Read(14400, (Card, 1)), [roulette, role, card, Said(1232, Card, 1)]),
            ("a sale of the item", Read(14400, (Card, 1)), [roulette, role, card, Said(1688, Ring, 1) with { Gil = 30 }]), ("mail", Read(14400, (Card, 1)), [roulette, role, Said(675, Gil, 14400), card]),
            ("an item of another kind", Read(14400, (Card, 1)), [roulette, role, Said(28, Gil, 14400), card]),
        }) check(Match(read, logs).All(value => value.Flows.All(leg => leg.Asset != Gil)), "An uncertain reward got a source: " + name);
        // Without a fitting message for the gil the card keeps its own name, and the gil stays unknown.
        check(Match(Read(14400, (Card, 1)), card).Single().Flows.Single() is { Cause: FlowCause.ItemObtained } lone && lone.Asset == Card, "A card beside unknown gil lost its name.");
        // The card can also belong to another record of the same second. Then nobody knows which one.
        var twice = new CharacterCauseMatcher(frequency); twice.Begin(session); foreach (var log in new[] { roulette, role, card }) twice.AddLog(log);
        twice.AddQuantity(Read(14400, (Card, 1))); twice.AddQuantity(Read(0, (Card, 1)) with { Id = new(session.Id, CharacterInventoryProjector.Source, 3), MonotonicTicks = Mono(10.5) });
        check(twice.Advance(Mono(13)).IsEmpty, "A card that fits two records was given to one of them.");
        Console.WriteLine("Gil and items of one duty reward, each with its own notification, passed.");
    }
}
