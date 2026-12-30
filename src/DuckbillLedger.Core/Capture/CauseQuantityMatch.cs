using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>Shared numeric/location contract for already validated immutable originals.
/// This proves the complete primary/counterpart amount, not temporal/causal uniqueness.
/// The live matcher owns its clock/graph window; the writer also checks actual application.</summary>
public static class CauseQuantityMatch
{
    public static bool Forward(CaptureEnvelope value) => value.Id.Source == CharacterInventoryProjector.Source ||
        value.Id.Source is CharacterKeyItemsProjector.Source or CharacterArmouryProjector.Source or CharacterCurrencyProjector.Source &&
        !value.Updates.IsDefaultOrEmpty && value.Updates.All(update => !update.IsBaseline && update.Verified);

    public static bool Matches(CaptureEnvelope q, CauseLog log)
    {
        if (q.Id.Session != log.Id.Session || q.Updates.IsDefaultOrEmpty || q.Updates.Any(update => !update.Verified || update.IsBaseline)) return false;
        var cause = CauseLogContracts.Cause(log);
        var direction = CauseLogContracts.Direction(cause);
        if (!ItemElsewhere(q, log) && !MatchesAsset(q, log.Asset, direction, log.Quantity, cause)) return false;
        return CauseLogContracts.SecondaryAsset(log) is not { } secondary ||
            MatchesAsset(q, secondary, -direction, CauseLogContracts.SecondaryQuantity(log), cause);
    }

    /// <summary>A bought item can arrive in the armoury or a moment after the gil, which is another record.
    /// The exact price is then still proven by the wallet alone. Nothing is said about the item.</summary>
    public static bool ItemElsewhere(CaptureEnvelope q, CauseLog log) => CauseLogContracts.Cause(log.LogId) == FlowCause.MarketPurchase &&
        !q.Updates.Any(update => update.Values.Any(value => value.Asset == log.Asset && value.Before != value.After));

    private static bool MatchesAsset(CaptureEnvelope q, AssetKey asset, int direction, long amount, FlowCause cause)
    {
        long total = 0;
        foreach (var update in q.Updates)
        foreach (var value in update.Values)
        {
            if (value.Asset != asset) continue;
            if (!update.Verified || update.IsBaseline || value.Before is null ||
                !CauseLogContracts.AllowsQuantity(asset, update.Domain, q.Character, q.Id.Source, cause) ||
                value.IsCurrency != CauseLogContracts.IsCurrency(asset)) return false;
            var delta = value.After - value.Before.Value;
            if (delta == 0) continue;
            if (Math.Sign(delta) != direction) return false;
            var magnitude = Math.Abs(delta);
            if (magnitude > amount - total) return false;
            total += magnitude;
        }
        return total == amount;
    }
}
