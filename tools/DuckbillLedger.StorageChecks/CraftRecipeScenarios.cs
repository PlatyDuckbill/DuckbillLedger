using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CraftRecipeScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9896);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(1)));
    private static readonly AssetKey Result = new(AssetNamespace.Item, 4200), Input = new(AssetNamespace.Item, 7100),
        HqInput = new(AssetNamespace.Item, 7100, true), Second = new(AssetNamespace.Item, 7200), Crystal = new(AssetNamespace.Item, 2);
    private static readonly CraftRecipeEvidence Recipe = new(123, Result.Id, 2, [new(Input.Id, 3), new(Second.Id, 2), new(Crystal.Id, 1)]);
    private static LedgerDomain Domain(int container) => new("character", Character.ContentId, container);
    private static CaptureEnvelope Q(LedgerSession s, int factor = 1) => new(Character, new(s.Id, CharacterInventoryProjector.Source, 2), At.AddSeconds(1), 1000,
        "current-view", "offline crafting fixture", [
            new(Domain(0), 1, false, true, [new(Result, "result", false, 0, 2 * factor), new(Input, "material", false, 20, 20 - 2 * factor), new(Second, "second", false, 50, 50 - 2 * factor)]),
            new(Domain(1), 1, false, true, [new(HqInput, "hq material", false, 10, 10 - factor)]),
            new(Domain(2001), 1, false, true, [new(Crystal, "crystal", true, 10, 10 - factor)])], []);
    private static CauseLog Log(LedgerSession s, int factor = 1) => new(new(s.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 1157, CauseActor.Local,
        Result, 2 * factor, 0, At.AddMilliseconds(1100), 1100, CraftRecipe: Recipe);
    private static CaptureEnvelope Raw(LedgerSession s, CauseLog log) => new(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);
    private static CharacterCauseMatcher Matcher(LedgerSession s) { var m = new CharacterCauseMatcher(1000); m.Begin(s); return m; }
    private static CaptureEnvelope Match(LedgerSession s, CaptureEnvelope q, CauseLog log)
    { var m = Matcher(s); if (!m.AddQuantity(q) || !m.AddLog(log)) throw new InvalidOperationException("Craft matcher preparation."); return m.Advance(3000).Single(); }
    private static CaptureEnvelope Change(CaptureEnvelope q, int domain, AssetKey key, Func<BalanceValue, BalanceValue> change) => q with
    { Updates = q.Updates.Select(u => u.Domain.Container == domain ? u with { Values = u.Values.Select(value => value.Asset == key ? change(value) : value).ToImmutableArray() } : u).ToImmutableArray() };

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var named = ImmutableHashSet.Create(Result.Id, Input.Id, Second.Id, Crystal.Id);
        check(Recipe.IsValid && CraftRecipeCatalog.Select([Recipe], named).Single().Value == Recipe &&
            CraftRecipeCatalog.Select([Recipe, Recipe with { Recipe = 124 }], named).IsEmpty &&
            CraftRecipeCatalog.Select([Recipe, Recipe with { Recipe = 124, Amount = 0 }], named).IsEmpty &&
            CraftRecipeCatalog.Select([Recipe, Recipe with { Recipe = 124 }, Recipe with { Recipe = 125 }], named).IsEmpty,
            "Recipe selection filtered a hidden/invalid second candidate before deciding uniqueness.");
        check(CraftRecipeCatalog.Select([Recipe], named.Remove(Input.Id)).IsEmpty &&
            CraftRecipeCatalog.Select([Recipe, Recipe with { Result = 8000 }], named.Add(8000)).IsEmpty &&
            !InvalidSelf().IsValid, "Recipe catalog accepted missing items/duplicate row IDs/self input.");
        var s = new LedgerSession(Guid.NewGuid(), Character); var q = Q(s); var log = Log(s);
        check(CauseLogContracts.IsValid(log) && !CauseLogContracts.IsValid(log with { LogId = 535 }) &&
            !CauseLogContracts.IsValid(log with { CraftRecipe = Recipe with { Result = 9999 } }), "Recipe metadata was attached to an unrelated result/action.");
        var full = Match(s, q, log);
        check(full.ContractVersion == CraftRecipeMatch.Version && full.Flows.Length == 5 && full.Flows.All(f => f.Cause == FlowCause.Crafting &&
            f.Kind == FlowKind.Conversion && f.Confidence == Confidence.Estimated) && full.Flows.Single(f => f.Asset == HqInput).Quantity == 1 &&
            full.Flows.Single(f => f.Asset == Crystal).IsCurrency && full.Flows.Where(f => f.IsOutflow).Sum(f => f.Quantity) == 6,
            "Complete craft lost HQ/crystal units or became confirmed income.");
        var scaled = Match(s, Q(s, 3), Log(s, 3));
        check(scaled.Flows.Single(f => f.Asset == Result).Quantity == 6 && scaled.Flows.Where(f => f.IsOutflow).Sum(f => f.Quantity) == 18,
            "Recipe output amount did not scale the exact observed input quantities.");
        var fallbackCases = new[]
        {
            q with { Updates = q.Updates.RemoveAt(2) }, // A separate/unobserved crystal read is not completed by guessing.
            Change(q, 0, Input, value => value with { After = 19 }),
            Change(q, 1, HqInput, value => value with { After = 11 }),
            q with { Updates = q.Updates.Add(new(Domain(2), 1, false, true, [new(new(AssetNamespace.Item, 9999), "unrelated", false, 10, 9)])) },
            q with { Updates = q.Updates.Add(new(Domain(2), 1, false, true, [new(new(AssetNamespace.Item, Result.Id, true), "other output quality", false, 0, 1)])) },
            Change(q, 2001, Crystal, value => value with { IsCurrency = false }),
            q with { Flows = [new(Domain(0), Input, "unrelated flow", false, FlowKind.Unknown, 1, Confidence.Unclassified, true, "offline")] },
        };
        foreach (var candidate in fallbackCases)
        {
            check(!CraftRecipeMatch.TryMatch(candidate, log, out _), "Incomplete/extra/mixed quality/invalid unit frame became a full craft.");
            var resultOnly = Match(s, candidate, log);
            check(resultOnly.ContractVersion != CraftRecipeMatch.Version && resultOnly.Flows.Length == 1 && resultOnly.Flows[0].Cause == FlowCause.CraftResult,
                "Incomplete full-recipe evidence did not preserve existing result-only behavior.");
        }
        check(Match(s, q, log with { CraftRecipe = null }).Flows.Length == 1 &&
            !CraftRecipeMatch.TryMatch(q, log with { Quantity = 3 }, out _) &&
            !CraftRecipeMatch.TryMatch(q, log with { Quantity = int.MaxValue - 1 }, out _),
            "Missing recipe/nonintegral batch/overflow created material evidence.");
        var m = Matcher(s); m.AddQuantity(q); m.AddLog(log); m.AddLog(log with { Id = log.Id with { Sequence = 2 }, Receipt = Guid.NewGuid() });
        check(m.Advance(3000).IsEmpty && m.Status.Ambiguous == 1, "Multiple crafting callbacks claimed one quantity frame.");
        m = Matcher(s); m.AddQuantity(q); m.AddLog(log); m.Invalidate();
        check(m.Advance(3000).IsEmpty, "Recipe evidence crossed an invalidated quantity window.");
        var legacy = JsonSerializer.Serialize(log with { CraftRecipe = null });
        var decoded = JsonSerializer.Deserialize<CauseLog>(JsonSerializer.Serialize(log))!;
        check(!legacy.Contains("CraftRecipe") && decoded.CraftRecipe!.Recipe == Recipe.Recipe && decoded.CraftRecipe.Ingredients.SequenceEqual(Recipe.Ingredients) &&
            Match(s, q, decoded).Flows.Length == 5, "Optional recipe snapshot changed legacy JSON or could not verify after deserialization.");
        await PersistAsync(Path.Combine(root, "craft-recipe"), s, q, log, full, check);
        await ParentGuardAsync(Path.Combine(root, "craft-recipe-parent"), false, check);
        await ParentGuardAsync(Path.Combine(root, "craft-recipe-old-result"), true, check);
        Console.WriteLine("Unique recipe snapshots, full materials/HQ/crystals/result matching, scaled/fallback/ambiguity, whole persisted proof, duplicate-parent prevention, statistics and legacy JSON passed.");
    }

    private static CraftRecipeEvidence InvalidSelf() => Recipe with { Ingredients = [new(Result.Id, 1)] };

    private static async Task ParentGuardAsync(string folder, bool priorResultOnly, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), Character); var q = Q(s); var log = Log(s);
        var baseline = q with { Id = q.Id with { Sequence = 1 }, ObservedAt = At, MonotonicTicks = 0,
            Updates = q.Updates.Select(u => u with { IsBaseline = true, Values = u.Values.Select(value => value with { Before = null, After = value.Before!.Value }).ToImmutableArray() }).ToImmutableArray() };
        if (!priorResultOnly) q = Change(q, 0, Input, value => value with { Before = 19, After = 17 }); // Same apparent delta; wrong actual prebalance.
        var full = Match(s, q, log);
        await using var writer = await LedgerWorkspace.OpenAsync(Path.Combine(folder, "ledger.db"), s, LedgerPurpose.Offline);
        var reader = new LedgerReader(writer.DatabasePath, Character, LedgerPurpose.Offline);
        foreach (var e in new[] { baseline, q, Raw(s, log) })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Craft parent guard setup.");
        if (priorResultOnly)
        {
            var old = Match(s, q, log with { CraftRecipe = null }) with { Id = new(s.Id, CauseLogContracts.FlowSource, 50) };
            if (writer.TryEnqueue(old) != AdmissionResult.Accepted) throw new InvalidOperationException("Old result fixture setup.");
            await writer.FlushAsync();
            check((await reader.DetailAsync((await reader.HistoryAsync(Filter)).Items.Single(item => item.Id == old.Id).Commit)).FlowVerified.Single(),
                "Result-only compatibility fixture was not actually accepted before enrichment attempt.");
        }
        if (writer.TryEnqueue(full) != AdmissionResult.Accepted) throw new InvalidOperationException("Craft parent guard full setup.");
        await writer.FlushAsync();
        var detail = await reader.DetailAsync((await reader.HistoryAsync(Filter)).Items.Single(item => item.Id == full.Id).Commit);
        check(detail.Item.HasGap && detail.FlowVerified.All(value => !value), priorResultOnly
            ? "Craft enrichment counted a quantity parent already interpreted as result-only."
            : "One unapplied material domain allowed the other craft legs into verified statistics.");
    }

    private static async Task PersistAsync(string folder, LedgerSession s, CaptureEnvelope q, CauseLog log, CaptureEnvelope full, Action<bool, string> check)
    {
        var path = Path.Combine(folder, "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var baseline = q with { Id = q.Id with { Sequence = 1 }, ObservedAt = At, MonotonicTicks = 0,
            Updates = q.Updates.Select(u => u with { IsBaseline = true, Values = u.Values.Select(value => value with { Before = null, After = value.Before!.Value }).ToImmutableArray() }).ToImmutableArray() };
        foreach (var e in new[] { baseline, q, Raw(s, log) })
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Craft persistence preparation.");
        await writer.FlushAsync();
        var invalid = new List<CaptureEnvelope>
        {
            full with { Flows = full.Flows.RemoveAt(full.Flows.Length - 1) },
            full with { Flows = full.Flows.SetItem(0, full.Flows[0] with { Quantity = full.Flows[0].Quantity + 1 }) },
            full with { Flows = full.Flows.SetItem(0, full.Flows[0] with { Name = "later display label" }) },
            full with { Flows = full.Flows.SetItem(0, full.Flows[0] with { Confidence = Confidence.Confirmed }) },
            full with { Flows = full.Flows.SetItem(1, full.Flows[1] with { ReceiptLeg = 0 }) },
            full with { Flows = full.Flows.SetItem(1, full.Flows[1] with { QuantityVerified = false }) },
            full with { ObservedAt = full.ObservedAt.AddTicks(1) },
            full with { ContractVersion = "quantity-log-match/v1" },
        };
        long seq = 100;
        // Invalid groups are deliberately tried before the valid receipt, not hidden by replay checks.
        foreach (var bad in invalid)
        {
            var attempt = bad with { Id = bad.Id with { Sequence = ++seq } };
            if (writer.TryEnqueue(attempt) != AdmissionResult.Accepted) throw new InvalidOperationException("Craft invalid fixture admission.");
            await writer.FlushAsync();
            var row = (await reader.HistoryAsync(Filter)).Items.Single(item => item.Id == attempt.Id);
            var detail = await reader.DetailAsync(row.Commit);
            check(row.HasGap && row.Confidence == Confidence.Unclassified && detail.FlowVerified.All(value => !value),
                "Malformed full craft group was partially accepted before valid evidence: " + seq);
        }
        if (writer.TryEnqueue(full) != AdmissionResult.Accepted) throw new InvalidOperationException("Craft full receipt admission.");
        await writer.FlushAsync();
        var history = await reader.HistoryAsync(Filter);
        check((await reader.DetailAsync(history.Items.Single(item => item.Id == full.Id).Commit)).FlowVerified.All(value => value),
            "Complete exact craft group failed after rejected malformed groups.");
        var dashboard = await reader.DashboardAsync(Filter);
        check(dashboard.Holdings.Single(h => h.Asset == Result).Quantity == 2 && dashboard.Holdings.Single(h => h.Asset == Input).Quantity == 18 &&
            dashboard.Holdings.Single(h => h.Asset == HqInput).Quantity == 9 && dashboard.Totals.IsEmpty,
            "Craft interpretation reapplied a holding or entered confirmed totals.");
        var repeat = full with { Id = full.Id with { Sequence = 200 } };
        if (writer.TryEnqueue(repeat) != AdmissionResult.Accepted) throw new InvalidOperationException("Craft replay fixture admission.");
        await writer.FlushAsync(); history = await reader.HistoryAsync(Filter);
        check((await reader.DetailAsync(history.Items.Single(item => item.Id == repeat.Id).Commit)).FlowVerified.All(value => !value),
            "A different supplementary ID counted the same complete craft parent again.");
        var stats = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Where(row => row.Cause == FlowCause.Crafting).Sum(row => row.Estimated.ConversionIn) == 2 &&
            stats.Rows.Where(row => row.Cause == FlowCause.Crafting).Sum(row => row.Estimated.ConversionOut) == 6 &&
            stats.Rows.Single(row => row.Cause == FlowCause.Crafting && row.Asset == HqInput).Estimated.ConversionOut == 1,
            "Full craft statistics lost units or counted a rejected/duplicate group.");
        var exported = Path.Combine(folder, "craft.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, Filter, exported) > full.Flows.Length &&
            (await File.ReadAllTextAsync(exported)).Contains("recipe=123", StringComparison.Ordinal), "Craft snapshot/evidence did not reach whole raw CSV.");
        using (var db = SqliteRuntime.Open(path, true))
        using (var command = SqliteRuntime.Command(db, "EXPLAIN QUERY PLAN " + LedgerWriter.CraftParentClaimSql, ("$current", repeat.Id.ToString()), ("$q", q.Id.ToString())))
        using (var rows = command.ExecuteReader())
        {
            var plan = new List<string>(); while (rows.Read()) plan.Add(rows.GetString(3));
            check(plan.Any(value => value.Contains("SEARCH o USING INDEX ix_cause_parent", StringComparison.Ordinal)), "Craft parent replay check scans full observation history.");
        }
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        var saved = new LedgerReader(Path.Combine(backup.Directory, "ledger.db"), Character, LedgerPurpose.Offline);
        var savedStats = await saved.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(savedStats.Rows.Where(row => row.Cause == FlowCause.Crafting).Sum(row => row.Estimated.ConversionIn) == 2,
            "Craft recipe proof/statistics changed in a consistent backup.");
    }
}
