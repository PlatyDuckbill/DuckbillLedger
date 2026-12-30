using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>Places of the rows, and items that go into or out of the armoire and the dresser. Synthetic values in an artifact ledger.</summary>
internal static class DutyRowScenarios
{
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "duty-rows", Guid.NewGuid().ToString("N"), "ledger.db"); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var session = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9971)); var start = DateTimeOffset.UtcNow.AddMinutes(-20); LedgerDomain Own(int container) => new("character", 9971, container);
        var held = new Dictionary<(int, AssetKey), long>(); var sequences = new Dictionary<string, long>(); static AssetKey Item(uint id, bool hq = false) => new(AssetNamespace.Item, id, hq);
        CaptureEnvelope Read(string source, double second, bool first, CapturePlace? place, params (int Container, AssetKey Asset, long After)[] rows)
        {
            sequences[source] = sequences.GetValueOrDefault(source) + 1; var updates = new List<DomainUpdate>(); var flows = new List<FlowLeg>(); var store = source is CharacterCabinetProjector.Source or CharacterDresserProjector.Source;
            foreach (var group in rows.GroupBy(row => row.Container))
                updates.Add(new(Own(group.Key), 1, first, true, [.. group.Select(row => new BalanceValue(row.Asset, "Item " + row.Asset.Id, row.Asset == Gil, first ? null : held.GetValueOrDefault((row.Container, row.Asset)), row.After))]));
            foreach (var (container, asset, after) in rows)
            {
                var change = after - held.GetValueOrDefault((container, asset)); held[(container, asset)] = after;
                if (!first && !store) flows.Add(new(Own(container), asset, "Item " + asset.Id, asset == Gil, FlowKind.Unknown, Math.Abs(change), Confidence.Unclassified, true, "synthetic", change < 0));
            }
            return new(session.Character, new(session.Id, source, sequences[source]), start.AddSeconds(second), (long)((1000 + second) * Stopwatch.Frequency), store ? source : "offline-duty/v1", "synthetic", [.. updates], [.. flows], Place: place);
        }
        const string Bag = CharacterInventoryProjector.Source, Armoury = CharacterArmouryProjector.Source, Armoire = CharacterCabinetProjector.Source, Dresser = CharacterDresserProjector.Source;
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character); var saved = new Dictionary<string, double>();
        void Save(string name, CaptureEnvelope value) { check(writer.TryEnqueue(value) == AdmissionResult.Accepted, "A synthetic record was refused: " + name); saved[name] = (value.ObservedAt - start).TotalSeconds; }
        uint[] pieces = [.. Enumerable.Range(0, 15).Select(i => (uint)(5000 + i))];
        Save("bag", Read(Bag, 0, true, null, [(2000, Gil, 1000), .. pieces.Where(id => id != 5012).Select(id => (0, Item(id), 1L)), (0, Item(5003, true), 1), (0, Item(5012), 5)]));
        Save("armoury", Read(Armoury, 0.1, true, null, (3500, Item(6000), 1))); Save("armoire", Read(Armoire, 0.2, true, null, (40000, Item(9000), 1))); Save("dresser", Read(Dresser, 0.3, true, null, (40001, Item(9001), 1)));
        var stay = new CapturePlace(1036, 4, 1_798_000_000);
        // As the user saw it: two pieces leave the bag one after the other, and one read of the armoire has both.
        Save("coat", Read(Bag, 10, false, new(132), (0, Item(5000), 0))); Save("boots", Read(Bag, 11.2, false, new(132), (0, Item(5001), 0))); Save("both", Read(Armoire, 11.6, false, null, (40000, Item(5000), 1), (40000, Item(5001), 1)));
        Save("back", Read(Armoire, 20, false, null, (40000, Item(5000), 0))); Save("coat back", Read(Bag, 19, false, null, (0, Item(5000), 1)));
        Save("worn", Read(Armoury, 30, false, null, (3500, Item(6000), 0))); Save("worn in", Read(Dresser, 32, false, null, (40001, Item(6000), 1)));
        Save("fine", Read(Bag, 40, false, null, (0, Item(5003, true), 0))); Save("fine in", Read(Dresser, 41, false, null, (40001, Item(5003, true), 1)));
        // Not a move: only one half, too late, twice, together with another change, or more than one piece.
        Save("lost", Read(Bag, 50, false, null, (0, Item(5004), 0)));
        Save("late", Read(Bag, 60, false, null, (0, Item(5005), 0))); Save("late in", Read(Armoire, 64.5, false, null, (40000, Item(5005), 1)));
        Save("once", Read(Bag, 70, false, null, (0, Item(5006), 0))); Save("again", Read(Bag, 70.5, false, null, (0, Item(5006), 1))); Save("once more", Read(Bag, 71, false, null, (0, Item(5006), 0))); Save("one in", Read(Armoire, 72, false, null, (40000, Item(5006), 1)));
        Save("with gil", Read(Bag, 80, false, null, (0, Item(5007), 0), (2000, Gil, 900))); Save("gil in", Read(Armoire, 81, false, null, (40000, Item(5007), 1)));
        Save("two", Read(Bag, 90, false, null, (0, Item(5012), 3))); Save("two in", Read(Armoire, 91, false, null, (40000, Item(5012), 1)));
        Save("more", Read(Bag, 100, false, null, (0, Item(5008), 2))); Save("more in", Read(Armoire, 101, false, null, (40000, Item(5008), 1)));
        // What one duty gave, with its number, and a place that was saved before stays had numbers.
        Save("reward", Read(Bag, 200, false, stay, (2000, Gil, 5900))); Save("loot", Read(Bag, 205, false, stay with { Territory = 1037 }, (0, Item(5009), 2))); Save("old", Read(Bag, 300, false, new(1036, 4), (2000, Gil, 6900)));
        // Two items of one coffer in one record, and a piece that goes to the armoury. The saved evidence must prove each of them again.
        var matcher = new CharacterCauseMatcher(Stopwatch.Frequency); matcher.Begin(session); long logs = 0; var made = new List<CaptureEnvelope>();
        CauseLog Told(double second, AssetKey asset, bool loot) => new(new(session.Id, CauseLogContracts.LogSource, ++logs), Guid.NewGuid(), 1232, CauseActor.Local, asset, 1, 0, start.AddSeconds(second), (long)((1000 + second) * Stopwatch.Frequency), Place: stay, Loot: loot);
        void Gain(string name, CaptureEnvelope quantity, params CauseLog[] messages)
        {
            foreach (var log in messages) { check(writer.TryEnqueue(new(session.Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], [])) == AdmissionResult.Accepted, "A message was refused."); matcher.AddLog(log); }
            Save(name, quantity); matcher.AddQuantity(quantity); foreach (var match in matcher.Advance(quantity.MonotonicTicks + 3 * Stopwatch.Frequency)) { made.Add(match); check(writer.TryEnqueue(match) == AdmissionResult.Accepted, "A match was refused."); }
        }
        Gain("coffer", Read(Bag, 210, false, stay, (0, Item(5010), 2), (0, Item(5011), 2)), Told(210, Item(5010), true), Told(210, Item(5011), false));
        Gain("to armoury", Read(Armoury, 220, false, stay, (3500, Item(6001), 1)), Told(220, Item(6001), true));
        Gain("completed", Read(Bag, 225, false, stay, (0, Item(5014), 2)), Told(225, Item(5014), false) with { Finish = true });
        await writer.FlushAsync(); check(made.Count == 4, "The items of a coffer were not matched: " + made.Count);
        // An item that was never on the list must not be saved as one from a coffer.
        Gain("alone", Read(Bag, 230, false, stay, (0, Item(5013), 2))); var plain = Told(230, Item(5013), false); var alone = new CharacterCauseMatcher(Stopwatch.Frequency); alone.Begin(session); alone.AddLog(plain);
        alone.AddQuantity(Read(Bag, 230, false, stay, (0, Item(5013), 3)) with { Id = new(session.Id, Bag, sequences[Bag] - 1), Updates = [new(Own(0), 1, false, true, [new(Item(5013), "Item 5013", false, 1, 2)])] });
        check(writer.TryEnqueue(new(session.Character, plain.Id, plain.ObservedAt, plain.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(plain), [], [])) == AdmissionResult.Accepted, "A message was refused."); var right = alone.Advance((long)(1233 * (double)Stopwatch.Frequency)).Single();
        check(writer.TryEnqueue(right with { Id = new(session.Id, CauseLogContracts.FlowSource, 900), Flows = [right.Flows[0] with { Cause = FlowCause.DutyLoot }] }) == AdmissionResult.Accepted, "The forged record did not reach the writer."); await writer.FlushAsync();

        var reader = new LedgerReader(path, session.Character, LedgerPurpose.Character); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(10));
        // Both halves are found on any page size.
        foreach (var size in new[] { 200, 3, 1 })
        {
            var rows = new List<LedgerActivity>(); HistoryCursor? next = null; do { var page = await reader.ActivitiesAsync(new(range), size, next); rows.AddRange(page.Items); next = page.Next; } while (next is not null);
            LedgerActivity Of(string name) => rows.Single(row => !row.HasGap && row.ObservationKind != QuantityObservationKind.None && Math.Abs((row.ObservedAt - start).TotalSeconds - saved[name]) < .01);
            var moves = new Dictionary<string, StorageMove>
            {
                ["coat"] = new(false, true, false), ["boots"] = new(false, true, false), ["both"] = new(false, true, true), ["back"] = new(false, false, true), ["coat back"] = new(false, false, false),
                ["worn"] = new(true, true, false), ["worn in"] = new(true, true, true), ["fine"] = new(true, true, false), ["fine in"] = new(true, true, true),
            };
            foreach (var name in saved.Keys) check(Of(name).Storage == (moves.TryGetValue(name, out var move) ? move : null), $"An item put away is not told apart: {name} {size} {Of(name).Storage}");
            check(Of("coffer") is { Cause: FlowCause.Unspecified, HasGap: false, Confidence: Confidence.Estimated } coffer && coffer.Causes.SequenceEqual([FlowCause.ItemObtained, FlowCause.DutyLoot]) && coffer.ItemCauses.Count == 2 && coffer.ItemCauses[Item(5010)] == FlowCause.DutyLoot && coffer.ItemCauses[Item(5011)] == FlowCause.ItemObtained &&
                Of("to armoury") is { Cause: FlowCause.DutyLoot, HasGap: false } && Of("completed") is { Cause: FlowCause.DutyFinish, HasGap: false } && Of("loot") is { Cause: FlowCause.Unspecified, ItemCauses.IsEmpty: true } && Of("alone") is { Cause: FlowCause.Unspecified, ItemCauses.IsEmpty: true }, "The items of a coffer lost their sources: " + size);
            check(Of("reward").Place == stay && Of("loot").Place == stay with { Territory = 1037 } && Of("old").Place == new CapturePlace(1036, 4) && Of("coat").Place == new CapturePlace(132) && Of("lost").Place is null, "A row lost its place: " + size);
        }
        var item = await reader.ActivitiesAsync(new HistoryFilter(range) { ItemId = 5000 }); check(item.Items.Length == 5 && item.Items.Count(row => row.Storage is not null) == 4, "The history of one item lost a half.");
        var money = await reader.MoneyFlowAsync(range); check(money.LastBalance == 6900 && money.UnresolvedIn == 6000 && money.UnresolvedOut == 100 && money.Income(true) == 0, "Places changed the totals.");
    }
}
