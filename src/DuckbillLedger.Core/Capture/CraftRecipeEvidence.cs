using System.Collections.Immutable;
using System.Text.Json.Serialization;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

public sealed record CraftIngredient(uint Item, long Amount);
/// <summary>Static numeric recipe evidence copied into the original log. No current sheet lookup
/// is required to verify an old interpretation after a game/data update.</summary>
public sealed record CraftRecipeEvidence(uint Recipe, uint Result, long Amount, ImmutableArray<CraftIngredient> Ingredients)
{
    [JsonIgnore]
    public bool IsValid => Recipe > 0 && Result > 1 && Amount is > 0 and <= ushort.MaxValue && !Ingredients.IsDefaultOrEmpty &&
        Ingredients.Length <= 10 && IngredientsAreValid();

    // Asked for every recipe of the game at the start of a recording, so it makes nothing.
    private bool IngredientsAreValid()
    {
        for (var i = 0; i < Ingredients.Length; i++)
        {
            if (Ingredients[i] is not { Item: > 1, Amount: > 0 and <= ushort.MaxValue } used || used.Item == Result) return false;
            for (var other = 0; other < i; other++) if (Ingredients[other].Item == used.Item) return false;
        }
        return true;
    }
}

public static class CraftRecipeCatalog
{
    public const int MaximumRows = 65536;
    public static ImmutableDictionary<uint, CraftRecipeEvidence> Select(ImmutableArray<CraftRecipeEvidence> rows, IReadOnlySet<uint> namedItems)
    {
        if (rows.IsDefault || rows.Length > MaximumRows || rows.Any(value => value is null) || namedItems is null ||
            rows.Select(value => value.Recipe).Distinct().Count() != rows.Length) return ImmutableDictionary<uint, CraftRecipeEvidence>.Empty;
        // Count every candidate before eligibility filtering. An invalid/hidden second recipe
        // must not make its sibling appear uniquely determined by the result item.
        var single = new Dictionary<uint, bool>(rows.Length);
        foreach (var value in rows) single[value.Result] = !single.ContainsKey(value.Result);
        return rows.Where(value => value.Result > 1 && single[value.Result])
            .Where(value => value.IsValid && namedItems.Contains(value.Result) && value.Ingredients.All(input => namedItems.Contains(input.Item)))
            .ToImmutableDictionary(value => value.Result);
    }
}

public sealed record CraftFlowPart(LedgerDomain Domain, AssetKey Asset, string Name, bool IsCurrency, long Delta);
public static class CraftRecipeMatch
{
    public const string Version = "quantity-craft-match/v1";
    /// <summary>Exact full-frame numerical compatibility only. It never promotes confidence.
    /// Split reads, returns/procs, extra changes or ambiguous recipes retain result-only evidence.</summary>
    public static bool TryMatch(CaptureEnvelope q, CauseLog log, out ImmutableArray<CraftFlowPart> parts)
    {
        parts = default;
        if (!q.IsValid || !CauseLogContracts.IsValid(log) || log.CraftRecipe is not { IsValid: true } recipe ||
            CauseLogContracts.Cause(log.LogId) != FlowCause.CraftResult || q.Id.Source != CharacterInventoryProjector.Source ||
            q.Id.Session != log.Id.Session || q.Updates.IsEmpty || !q.Flows.IsEmpty || q.Updates.Any(update => !update.Verified || update.IsBaseline) ||
            recipe.Result != log.Asset.Id || log.Quantity % recipe.Amount != 0) return false;
        var factor = log.Quantity / recipe.Amount;
        var expected = new Dictionary<uint, long>();
        foreach (var input in recipe.Ingredients)
        {
            if (factor <= 0 || input.Amount > int.MaxValue / factor) return false;
            expected.Add(input.Item, input.Amount * factor);
        }
        var totals = new Dictionary<uint, long>(); long resultTotal = 0;
        var found = ImmutableArray.CreateBuilder<CraftFlowPart>();
        foreach (var update in q.Updates)
        foreach (var value in update.Values)
        {
            if (value.Before is not { } before) return false;
            var delta = value.After - before; if (delta == 0) continue;
            var asset = value.Asset;
            if (update.Domain.Kind != "character" || update.Domain.OwnerId != q.Character.ContentId ||
                asset.Namespace != AssetNamespace.Item || asset.IsCollectable || asset.Id == 1 ||
                value.IsCurrency != CauseLogContracts.IsCurrency(asset) || CauseLogContracts.IsCurrency(asset) && asset.IsHq ||
                !(update.Domain.Container is >= 0 and <= 3 || asset.Id is >= 2 and <= 19 && update.Domain.Container == 2001)) return false;
            if (asset == log.Asset)
            {
                if (delta <= 0 || delta > log.Quantity - resultTotal) return false;
                resultTotal += delta;
            }
            else
            {
                if (delta >= 0 || !expected.TryGetValue(asset.Id, out var amount)) return false;
                var total = totals.GetValueOrDefault(asset.Id);
                if (-delta > amount - total) return false;
                totals[asset.Id] = total - delta;
            }
            found.Add(new(update.Domain, asset, value.Name, value.IsCurrency, delta));
        }
        if (resultTotal != log.Quantity || expected.Any(pair => totals.GetValueOrDefault(pair.Key) != pair.Value)) return false;
        parts = found.OrderBy(value => value.Domain.ToString(), StringComparer.Ordinal).ThenBy(value => LedgerKeys.Asset(value.Asset), StringComparer.Ordinal).ToImmutableArray();
        return true;
    }
}
