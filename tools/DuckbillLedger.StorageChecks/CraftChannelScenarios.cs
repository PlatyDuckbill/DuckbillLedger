using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CraftChannelScenarios
{
    private const long Frequency = 10_000_000, Tick = 100_000_000;
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9847);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(1)));
    private static readonly AssetKey Result = new(AssetNamespace.Item, 5361), Input = new(AssetNamespace.Item, 5380), Crystal = new(AssetNamespace.Item, 4);
    private static readonly CraftRecipeEvidence Recipe = new(1008, Result.Id, 1, [new(Input.Id, 3), new(Crystal.Id, 1)]);
    private static LedgerDomain Domain(int container) => new("character", Character.ContentId, container);
    private static CaptureEnvelope Quantity(LedgerSession s, int amount = 1) => new(Character, new(s.Id, CharacterInventoryProjector.Source, 2), At, Tick,
        "character-current-view/v1", "Synthetic offline dual craft channel fixture", [
            new(Domain(0), 1, false, true, [new(Result, "maple lumber", false, 0, amount), new(Input, "maple log", false, 3 * amount, 0)]),
            new(Domain(2001), 1, false, true, [new(Crystal, "wind shard", true, 1797, 1797 - amount)])], []);
    private static CauseLog Log(LedgerSession s, bool primary, int amount = 1) => new(new(s.Id, CauseLogContracts.LogSource, primary ? 2 : 1), Guid.NewGuid(),
        amount == 1 ? primary ? 1156u : 1158u : primary ? 1157u : 1159u, CauseActor.Local, Result, amount, 0,
        At.AddTicks(primary ? 688710 : 445096), Tick + (primary ? 688710 : 445096), CraftRecipe: Recipe);
    private static CharacterCauseMatcher Matcher(LedgerSession s) { var m = new CharacterCauseMatcher(Frequency); m.Begin(s); return m; }
    private static void Add(CharacterCauseMatcher m, CaptureEnvelope q, params CauseLog[] logs)
    {
        if (!m.AddQuantity(q) || logs.Any(log => !m.AddLog(log))) throw new InvalidOperationException("Craft channel fixture setup.");
    }
    private static CaptureEnvelope Raw(CauseLog log) => new(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), Character); var q = Quantity(s); var primary = Log(s, true); var supplement = Log(s, false);
        var m = Matcher(s); Add(m, q, supplement, primary);
        var results = m.Advance(Tick + 2 * Frequency);
        await File.WriteAllTextAsync(Path.Combine(root, "craft-channel-replay.json"), JsonSerializer.Serialize(new
        { Scope = "Synthetic Offline numeric replay of user shape; no user identifiers/database", Primary = primary.LogId, Supplementary = supplement.LogId,
            DeltaMilliseconds = (primary.MonotonicTicks - supplement.MonotonicTicks) * 1000d / Frequency, Matched = m.Status.Matched,
            Flows = results.SelectMany(e => e.Flows).Select(f => new { f.Asset.Id, f.Quantity, f.IsOutflow, f.Cause, f.Confidence }) }, new JsonSerializerOptions { WriteIndented = true }));
        check(results.Length == 1 && results[0].ContractVersion == CraftRecipeMatch.Version && results[0].Flows.Length == 3 &&
            results[0].Flows.All(f => f.CauseObservation == primary.Id.ToString() && f.ReceiptId == primary.Receipt && f.Confidence == Confidence.Estimated) &&
            m.Status.Matched == 1 && m.Status.Ambiguous == 0 && m.Status.Logs == 0,
            "Dual craft channels1158/1156 rejected one exact complete recipe or counted the supplementary channel separately.");

        foreach (var amount in new[] { 1, 2, 10 })
        foreach (var reverse in new[] { false, true })
        {
            var a = Log(s, true, amount); var b = Log(s, false, amount) with { Actor = CauseActor.Unknown };
            m = Matcher(s); Add(m, Quantity(s, amount), reverse ? [a, b] : [b, a]);
            var one = m.Advance(Tick + 2 * Frequency);
            check(one.Length == 1 && one[0].Flows.Single(f => f.Asset == Result).Quantity == amount &&
                one[0].Flows.All(f => f.CauseObservation == a.Id.ToString()) && m.Status.Logs == 0,
                "Craft channel order/batch/Unknown supplementary actor changed exact primary selection.");
        }
        var hq = new AssetKey(AssetNamespace.Item, Result.Id, true);
        var hqQ = q with { Updates = q.Updates.Select(u => u with { Values = u.Values.Select(v => v.Asset == Result ? v with { Asset = hq } : v).ToImmutableArray() }).ToImmutableArray() };
        m = Matcher(s); Add(m, hqQ, primary with { Asset = hq }, supplement with { Asset = hq });
        check(m.Advance(Tick + 2 * Frequency).Single().Flows.Single(f => !f.IsOutflow).Asset == hq, "HQ dual channel craft lost exact output quality.");

        foreach (var (label, frame, logs) in new (string, CaptureEnvelope, CauseLog[])[]
        {
            ("two primary channels", q, [primary, Copy(primary, 3)]),
            ("two supplementary channels", q, [supplement, Copy(supplement, 3)]),
            ("three candidates", q, [primary, supplement, Copy(primary, 3)]),
            ("ordinary obtain competitor", q, [primary, supplement, Copy(primary with { LogId = 750, CraftRecipe = null }, 3)]),
            ("wrong corresponding format", q, [primary, supplement with { LogId = 1159 }]),
            ("different recipe id", q, [primary, supplement with { CraftRecipe = Recipe with { Recipe = 1009 } }]),
            ("different recipe output amount", q, [primary, supplement with { CraftRecipe = Recipe with { Amount = 2 } }]),
            ("different recipe inputs", q, [primary, supplement with { CraftRecipe = Recipe with { Ingredients = [new(Input.Id, 2), new(Crystal.Id, 1)] } }]),
            ("missing primary recipe", q, [primary with { CraftRecipe = null }, supplement]),
            ("missing supplementary recipe", q, [primary, supplement with { CraftRecipe = null }]),
            ("split input frame", q with { Updates = q.Updates.RemoveAt(1) }, [primary, supplement]),
            ("unrelated additional change", q with { Updates = q.Updates.Add(new(Domain(1), 1, false, true, [new(new(AssetNamespace.Item, 9000), "unrelated", false, 1, 0)])) }, [primary, supplement]),
        })
        {
            m = Matcher(s); Add(m, frame, logs);
            check(m.Advance(Tick + 2 * Frequency).IsEmpty && m.Status.Ambiguous == 1, "Craft channel preference weakened ambiguity guard: " + label);
        }

        m = Matcher(s); Add(m, q, supplement, primary);
        var younger = q with { Id = q.Id with { Sequence = 3 }, MonotonicTicks = Tick + Frequency / 2 };
        if (!m.AddQuantity(younger)) throw new InvalidOperationException("Younger graph fixture setup.");
        check(m.Advance(Tick + 2 * Frequency).IsEmpty && m.Status.Ambiguous == 1 && m.Status.Quantities == 1 &&
            m.Advance(Tick + 3 * Frequency).IsEmpty && m.Status.Ambiguous == 2,
            "Dual craft channels bypassed a competing younger quantity or recycled blocked candidates.");

        m = Matcher(s); Add(m, q, primary, supplement); m.Invalidate();
        check(m.Advance(Tick + 2 * Frequency).IsEmpty && m.Status.Dropped == 3, "Craft channel evidence crossed a gap.");
        m = Matcher(s); Add(m, q, primary, supplement); m.Begin(new(Guid.NewGuid(), Character));
        check(!m.AddLog(primary) && !m.AddQuantity(q) && m.Advance(Tick + 2 * Frequency).IsEmpty, "Craft channel evidence crossed a session.");
        m = Matcher(s); Add(m, q, primary, supplement);
        check(m.Advance(Tick + 2 * Frequency - 1).IsEmpty, "Dual channels bypassed the original settling window.");
        check(m.Advance(Tick + 2 * Frequency).Length == 1, "Dual channels did not settle once ready.");
        if (!m.AddQuantity(younger)) throw new InvalidOperationException("Retired supplemental fixture setup.");
        check(m.Advance(Tick + 3 * Frequency).IsEmpty && m.Status.Unmatched == 1, "Supplementary craft log was reused after primary selection.");

        m = Matcher(s); Add(m, q, primary); var first = m.Advance(Tick + 2 * Frequency);
        var nextQ = q with { Id = q.Id with { Sequence = 3 }, MonotonicTicks = Tick + 4 * Frequency };
        Add(m, nextQ, Copy(primary with { MonotonicTicks = Tick + 4 * Frequency }, 3), Copy(supplement with { MonotonicTicks = Tick + 4 * Frequency }, 4));
        check(first.Length == 1 && m.Advance(Tick + 6 * Frequency).Length == 1 && m.Status.Matched == 2,
            "Equal later crafts were deduplicated by item/amount rather than matched independently.");
        foreach (var log in new[] { primary, supplement })
        {
            m = Matcher(s); Add(m, q, log);
            check(m.Advance(Tick + 2 * Frequency).Length == 1, "Single-channel legacy crafting behavior changed.");
        }
        m = Matcher(s); Add(m, q, primary);
        check(!m.AddLog(supplement with { Actor = CauseActor.Other }) && m.Advance(Tick + 2 * Frequency).Length == 1,
            "Other actor entered craft candidate preference.");
        await PersistAsync(root, s, q, primary, supplement, results[0], check);
        Console.WriteLine("Dual crafting channel replay, strict candidate preference, competing graph/gap/session guards, raw preservation and exactly-once stored craft passed.");
    }

    private static CauseLog Copy(CauseLog log, long sequence) => log with { Id = log.Id with { Sequence = sequence }, Receipt = Guid.NewGuid() };

    private static async Task PersistAsync(string root, LedgerSession s, CaptureEnvelope q, CauseLog primary, CauseLog supplement, CaptureEnvelope full, Action<bool, string> check)
    {
        var path = Path.Combine(root, "craft-channels", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var baseline = q with { Id = q.Id with { Sequence = 1 }, ObservedAt = At.AddSeconds(-1), MonotonicTicks = Tick - Frequency,
            Updates = q.Updates.Select(u => u with { IsBaseline = true, Values = u.Values.Select(v => v with { Before = null, After = v.Before!.Value }).ToImmutableArray() }).ToImmutableArray() };
        foreach (var e in new[] { baseline, q, Raw(supplement), Raw(primary), full })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Dual channel persistence setup.");
        await writer.FlushAsync();
        var history = await reader.HistoryAsync(Filter);
        var detail = await reader.DetailAsync(history.Items.Single(h => h.Id == full.Id).Commit);
        check(detail.FlowVerified.Length == 3 && detail.FlowVerified.All(v => v), "Selected craft failed original persisted parent proof.");
        foreach (var log in new[] { primary, supplement })
        {
            var original = await reader.DetailAsync(history.Items.Single(h => h.Id == log.Id).Commit);
            check(original.Original!.Evidence == JsonSerializer.Serialize(log), "Craft channel selection changed or removed a raw log.");
        }
        var dashboard = await reader.DashboardAsync(Filter);
        check(dashboard.Holdings.Single(h => h.Asset == Result).Quantity == 1 && dashboard.Holdings.Single(h => h.Asset == Input).Quantity == 0 &&
            dashboard.Holdings.Single(h => h.Asset == Crystal).Quantity == 1796 && dashboard.Totals.IsEmpty, "Dual channels reapplied quantities or promoted confirmed income.");
        var stats = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Where(r => r.Cause == FlowCause.Crafting).Sum(r => r.Estimated.ConversionIn) == 1 &&
            stats.Rows.Where(r => r.Cause == FlowCause.Crafting).Sum(r => r.Estimated.ConversionOut) == 4,
            "Dual channels duplicated the stored crafting totals.");

        // A separate valid proof from the supplementary original must still fail the existing
        // quantity-parent guard, even though it has a different receipt and log observation.
        var replayMatcher = Matcher(s); Add(replayMatcher, q, supplement);
        var replay = replayMatcher.Advance(Tick + 2 * Frequency).Single() with { Id = new(s.Id, CauseLogContracts.FlowSource, 50) };
        if (writer.TryEnqueue(replay) != AdmissionResult.Accepted) throw new InvalidOperationException("Supplementary replay setup.");
        await writer.FlushAsync();
        var rejected = await reader.DetailAsync((await reader.HistoryAsync(Filter)).Items.Single(h => h.Id == replay.Id).Commit);
        check(rejected.Item.HasGap && rejected.FlowVerified.All(v => !v), "Different craft channel receipt counted an already interpreted quantity parent.");
        var export = Path.Combine(root, "craft-channels", "raw.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, Filter, export) > 0 &&
            (await File.ReadAllTextAsync(export)).Contains("1158", StringComparison.Ordinal), "Supplementary original did not survive raw CSV export.");
    }
}
