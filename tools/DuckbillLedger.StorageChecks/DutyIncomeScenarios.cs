using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>Gil received inside a duty and several notifications for one wallet increase.
/// Artifact-only synthetic values. The game sends these notifications; none was received here.</summary>
internal static class DutyIncomeScenarios
{
    private static readonly AssetKey Gil = new(AssetNamespace.Item, 1);
    private static readonly CapturePlace Duty = new(1036, 4), Town = new(132);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        check(Duty.IsValid && Town.IsValid && !new CapturePlace(0, 4).IsValid && !new CapturePlace(1, 70000).IsValid && !new CapturePlace(70000).IsValid,
            "Place values were not bounded.");
        var character = new CharacterKey(GameRegion.Korea, 9943);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var frequency = Stopwatch.Frequency; var start = DateTimeOffset.UtcNow.AddMinutes(-20);
        long mono(int second) => 1000L * frequency + second * frequency;
        CauseLog Log(int second, uint id, long amount, long sequence, CapturePlace? place, CauseActor actor = CauseActor.Local) => new(
            new(session.Id, CauseLogContracts.LogSource, sequence), Guid.NewGuid(), id, actor, Gil, amount, 0, start.AddSeconds(second), mono(second), Place: place);
        CaptureEnvelope Quantity(int second, long before, long after, long sequence, CapturePlace? place) => new(character,
            new(session.Id, CharacterInventoryProjector.Source, sequence), start.AddSeconds(second), mono(second), "offline-duty/v1", "synthetic wallet",
            [new(wallet, 1, sequence == 1, true, [new(Gil, "Gil", true, sequence == 1 ? null : before, after)])],
            sequence == 1 ? [] : [new(wallet, Gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - before), Confidence.Unclassified, true, "synthetic unknown", after < before)], Place: place);
        ImmutableArray<CaptureEnvelope> Match(CaptureEnvelope quantity, params CauseLog[] logs)
        {
            var matcher = new CharacterCauseMatcher(frequency); matcher.Begin(session);
            foreach (var log in logs) matcher.AddLog(log);
            matcher.AddQuantity(quantity);
            return matcher.Advance(quantity.MonotonicTicks + 2 * frequency);
        }

        var one = Quantity(10, 1000, 1500, 2, Duty);
        foreach (var id in new uint[] { 1258, 1605, 1798 })
        foreach (var (place, expected) in new (CapturePlace?, FlowCause)[] { (Duty, FlowCause.DutyGil), (Town, FlowCause.GilObtained), (null, FlowCause.GilObtained) })
            check(Match(one, Log(10, id, 500, 1, place, CauseActor.Unknown)).Single().Flows.Single() is { Quantity: 500, Confidence: Confidence.Estimated, Kind: FlowKind.Acquisition } leg &&
                leg.Cause == expected, $"Generic gil was put in the wrong source: {id}/{place}");
        foreach (var (id, expected) in new[] { (2246u, FlowCause.RouletteBonus), (2244u, FlowCause.AdventurerBonus), (2163u, FlowCause.FirstTimeBonus) })
            check(Match(one, Log(10, id, 500, 1, Duty)).Single().Flows.Single().Cause == expected, "A duty changed a named bonus: " + id);
        check(CauseLogContracts.Cause(new CauseLog(new(session.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 1688, CauseActor.Local,
            new(AssetNamespace.Item, 5000), 1, 500, start, 1, Place: Duty)) == FlowCause.NpcSale, "A sale inside a duty became duty income.");
        check(!CauseLogContracts.IsValid(Log(10, 1258, 500, 1, new CapturePlace(0, 4))) && !(one with { Place = new CapturePlace(0) }).IsValid,
            "An impossible place was accepted.");

        // Records without a place keep their old bytes. New ones survive a round trip.
        var old = Log(10, 1258, 500, 1, null);
        check(!JsonSerializer.Serialize(old).Contains("Place", StringComparison.Ordinal) && !JsonSerializer.Serialize(one with { Place = null }).Contains("Place", StringComparison.Ordinal) &&
            JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(old with { Place = Duty }))!.Place == Duty &&
            JsonSerializer.Deserialize<CaptureEnvelope>(JsonSerializer.Serialize(one))!.Place == Duty, "The optional place changed an old record or was lost.");

        // One wallet increase, several notifications. All of them must add up to it exactly.
        CauseLog[] full = [Log(10, 2246, 12000, 1, Duty), Log(10, 2244, 4320, 2, Duty), Log(10, 2163, 500, 3, Duty), Log(10, 1258, 1220, 4, Duty, CauseActor.Unknown)];
        var sets = new (string Name, int Count, CauseLog[] Logs)[]
        {
            ("generic and roulette", 2, [full[0], full[3]]), ("generic and two bonuses", 3, [full[0], full[1], full[3]]),
            ("every kind", 4, full), ("two coffers", 2, [full[3], full[3] with { Id = full[3].Id with { Sequence = 5 }, Receipt = Guid.NewGuid(), Quantity = 40 }]),
        };
        foreach (var (name, count, logs) in sets)
        {
            var total = logs.Sum(log => log.Quantity);
            foreach (var order in new[] { logs, logs.Reverse().ToArray() })
            {
                var result = Match(Quantity(10, 1000, 1000 + total, 2, Duty), order);
                check(result.Length == 1 && result[0].ContractVersion == MoneyBonusSet.MixedVersion && result[0].Flows.Length == count &&
                    result[0].Flows.Sum(leg => leg.Quantity) == total && result[0].Flows.All(leg => leg.Confidence == Confidence.Estimated) &&
                    logs.All(log => result[0].Flows.Any(leg => leg.CauseObservation == log.Id.ToString() && leg.Quantity == log.Quantity && leg.Cause == CauseLogContracts.Cause(log))),
                    "An exact set was not split into its notifications: " + name);
            }
            foreach (var wrong in new[] { total - 1, total + 1 })
                check(Match(Quantity(10, 1000, 1000 + wrong, 2, Duty), logs).IsEmpty, "A set was split although the amounts differ: " + name + "/" + wrong);
        }
        check(Match(Quantity(10, 1000, 13220, 2, Duty), full[0], full[3], full[1] with { Actor = CauseActor.Unknown }).IsEmpty, "An unattributed bonus was ignored to make the sum fit.");
        check(Match(Quantity(10, 1000, 13220, 2, Duty), full[0], full[3], Log(10, 1688, 1, 6, Duty) with { Asset = new(AssetNamespace.Item, 5000), Gil = 30 }).IsEmpty,
            "A sale notification beside the set was ignored.");
        check(Match(Quantity(10, 1000, 17320, 2, Duty), full[0], full[1], Log(10, 1258, 16320, 6, Duty)).IsEmpty, "A possible total notification won against its bonuses.");
        var bonuses = Match(Quantity(10, 1000, 17320, 2, Duty), full[0], full[1]).Single();
        check(bonuses.ContractVersion == MoneyBonusSet.Version && bonuses.Flows.Length == 2, "A set of bonuses alone changed its stored contract.");
        var separate = new CharacterCauseMatcher(frequency); separate.Begin(session);
        separate.AddLog(full[0]); separate.AddLog(full[3]);
        separate.AddQuantity(Quantity(10, 1000, 13000, 2, Duty)); separate.AddQuantity(Quantity(10, 13000, 14220, 3, Duty));
        check(separate.Advance(mono(13)).Length == 2, "Two separate increases were joined into one set.");

        // The writer proves every part again from the saved originals.
        foreach (var (name, count, logs) in sets)
        {
            var path = Path.Combine(root, "duty-income", name.Replace(' ', '-'), "ledger.db");
            await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
            var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
            async Task Save(params CaptureEnvelope[] values)
            {
                foreach (var value in values) if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Duty fixture admission failed.");
                await writer.FlushAsync();
            }
            var total = logs.Sum(log => log.Quantity); var range = new HistoryRange(start.AddMinutes(-1), start.AddMinutes(10));
            var quantity = Quantity(10, 1000, 1000 + total, 2, Duty);
            await Save([Quantity(0, 0, 1000, 1, Town), .. logs.Select(log => new CaptureEnvelope(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], [])), quantity]);
            var result = Match(quantity, logs).Single();
            var forged = result with { ContractVersion = MoneyBonusSet.Version };
            await Save(forged with { Id = result.Id with { Sequence = 90 } });
            check((await reader.MoneyFlowAsync(range)).UnresolvedIn == total, "The writer accepted a mixed set under the bonus contract: " + name);
            if (result.Flows.Any(leg => leg.Cause == FlowCause.DutyGil))
            {
                await Save(result with { Id = result.Id with { Sequence = 91 }, Flows = [.. result.Flows.Select(leg => leg.Cause == FlowCause.DutyGil ? leg with { Cause = FlowCause.GilObtained } : leg)] });
                check((await reader.MoneyFlowAsync(range)).UnresolvedIn == total, "The writer accepted a source that differs from the saved place: " + name);
            }
            await Save(result with { Id = result.Id with { Sequence = 92 } });
            var money = await reader.MoneyFlowAsync(range);
            check(money.UnresolvedIn == 0 && money.Income(true) == total && money.Income(false) == 0 && money.LastBalance == 1000 + total &&
                logs.GroupBy(CauseLogContracts.Cause).All(group => money.Sources.Single(row => row.Cause == group.Key).EstimatedIncome == group.Sum(log => log.Quantity)),
                "Saved amounts of the set are wrong: " + name);
            await Save(result with { Id = result.Id with { Sequence = 93 } });
            check((await reader.MoneyFlowAsync(range)).Income(true) == total, "A repeated set was counted again: " + name);
            var history = await reader.HistoryAsync(new(range));
            var root_ = history.Items.Single(row => row.Id == quantity.Id);
            var detail = await reader.DetailAsync(root_.Commit);
            check(detail.Original?.Place == Duty && detail.SavedCauses.Single().Logs.Length == count && detail.SavedCauses[0].Logs.All(row => row.RecordedCauseLog?.Place == Duty),
                "The place or a linked notification is missing from the detail: " + name);
            var activities = await reader.ActivitiesAsync(new(range));
            check(activities.Items.Single(row => row.RootCommit == root_.Commit).EvidenceCount >= count + 2 &&
                activities.Items.All(row => !logs.Any(log => history.Items.Single(item => item.Id == log.Id).Commit == row.RootCommit)), "A notification of the set was listed separately: " + name);
        }
        Console.WriteLine("Place of received gil, duty source and exact notification sets passed.");
    }
}
