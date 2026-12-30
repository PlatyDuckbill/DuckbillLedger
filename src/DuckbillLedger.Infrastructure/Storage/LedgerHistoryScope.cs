using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // A mixed observation can contain an applied wallet update and a failed bag
    // update. Only decisions about the wallet itself (or the entire ledger) count.
    private const string WalletGap = """
        o.has_gap=1 AND EXISTS(SELECT 1 FROM Decisions d WHERE d.commit_id=o.commit_id
            AND d.domain IN($domain,'*') AND d.message<>'applied')
        """;

    private static bool WalletFilter(HistoryFilter filter) => filter.MoneyScope is not null || filter.UnresolvedMoneyOnly;
    private static AssetKey? SelectedAsset(HistoryFilter filter) => filter.UnresolvedMoneyOnly ?
        new AssetKey(AssetNamespace.Item, 1) : filter.ExactAsset;

    // Source amounts are properties of individual legs. The containing observation
    // may have a different minimum confidence, especially on a quantity parent.
    private static string WalletFlowSelection(HistoryFilter filter, string alias) => filter.MoneyScope switch
    {
        MoneyHistoryScope.SourceWithEstimates or MoneyHistoryScope.ConfirmedSource =>
            $" AND {alias}.currency=1 AND {alias}.verified=1 AND {alias}.kind IN(0,1) AND {alias}.confidence " +
            (filter.MoneyScope == MoneyHistoryScope.ConfirmedSource ? "=2" : "IN(1,2)"),
        MoneyHistoryScope.Income or MoneyHistoryScope.Expense =>
            $" AND {alias}.currency=1 AND {alias}.verified=1 AND {alias}.kind={(filter.MoneyScope == MoneyHistoryScope.Income ? 0 : 1)} AND {alias}.confidence IN(1,2)",
        not null => $" AND {alias}.currency=1",
        _ => ""
    };

    // A legacy missing unit is still inspectable evidence, never a proven gil amount.
    // Use the immutable ordinal, including empty updates. Do not consult current holdings.
    private const string WalletQuantityEvidence = $"""
        EXISTS(SELECT 1 FROM QuantityChanges q
            WHERE q.commit_id=o.commit_id AND q.domain=$domain AND q.asset=$filterAsset
            AND {OriginalQuantityUnit} IS NOT 0)
        """;

    private static string AssetUnitLeg(HistoryFilter filter, string flow) =>
        filter.AssetCurrency is null ? "" : $" AND {flow}.currency=$assetCurrency";

    private static string AssetQuantityEvidence(HistoryFilter filter) =>
        "EXISTS(SELECT 1 FROM QuantityChanges q WHERE q.commit_id=o.commit_id AND q.asset=$filterAsset" +
        (filter.Domain is null ? "" : " AND q.domain=$domain") +
        (filter.AssetCurrency is null ? "" : $" AND {OriginalQuantityUnit}=$assetCurrency") + ")";

    // The recorded unit and cause are grouping keys, not proof of a classification.
    // Keep unverified rows inspectable without relaxing ApplyCauseFilter or counting
    // them in confirmed/estimated amounts. Select the same leg inside mixed commits.
    private static string StatisticsLeg(HistoryFilter filter, string flow, string observation) =>
        filter.StatisticsFlow is null ? "" :
        $" AND {flow}.currency=$statUnit AND coalesce(json_extract({observation}.payload,'$.Flows['||{flow}.ordinal||'].Cause'),0)=$statCause";

    private static void ApplyStatisticsSelection(SqliteConnection db, HistoryFilter filter, ref string where,
        List<(string, object?)> parameters)
    {
        if (filter.QuantityRecordsOnly && filter.AssetCurrency is null)
            where += " AND " + (WalletFilter(filter) ? WalletQuantityEvidence : AssetQuantityEvidence(filter));
        if (filter.StatisticsFlow is not { } selection) return;
        parameters.Add(("$statUnit", selection.IsCurrency ? 1 : 0));
        parameters.Add(("$statCause", (int)selection.RecordedCause));
        string Match(string flow, string observation) => $"{flow}.asset=$filterAsset" +
            (filter.Domain is null ? "" : $" AND {flow}.domain {WithSales}") +
            StatisticsLeg(filter, flow, observation) + WalletFlowSelection(filter, flow);
        var applicable = filter.UnresolvedMoneyOnly ? MoneyUnresolvedSelection(db) : MoneyUnreplacedFlow(db);
        where += $" AND (EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND {Match("f", "o")} AND {applicable})";
        if (!filter.UnresolvedMoneyOnly)
        {
            // A verified interpretation can be displayed under its quantity parent.
            // Rejected interpretations stay separate, never lending their cause to it.
            var index = HasActivityIndexes(db, false) ? "INDEXED BY ix_cause_parent" : "";
            where += $"""
                 OR EXISTS(SELECT 1 FROM Observations ce {index}
                    WHERE ce.source='character-causes/v1' AND ce.commit_id<=$fence
                        AND ce.observed>=$from AND ce.observed<$to
                        AND json_extract(ce.payload,'$.Flows[0].QuantityObservation')=+o.stable_id
                        AND EXISTS(SELECT 1 FROM Flows cf WHERE cf.commit_id=ce.commit_id AND cf.verified=1 AND {Match("cf", "ce")}))
                """;
        }
        where += ")";
    }

    // Shared between raw and grouped pages and the observation predicate used
    // by statistics and export. A gap has no item leg, but is wallet evidence.
    private static void ApplyLegFilter(HistoryFilter filter, ref string where, List<(string, object?)> parameters,
        string? relatedFlows = null)
    {
        if (filter.ItemId is null && filter.Domain is null) return;
        var leg = "";
        if (filter.ItemId is { } item) { leg += " AND item_id=$item"; parameters.Add(("$item", (long)item)); }
        if (SelectedAsset(filter) is { } asset) { leg += " AND asset=$filterAsset"; parameters.Add(("$filterAsset", LedgerKeys.Asset(asset))); }
        if (filter.Domain is { } domain) { leg += $" AND domain {WithSales}"; parameters.Add(("$domain", domain)); }
        if (filter.AssetCurrency is { } currency)
        {
            parameters.Add(("$assetCurrency", currency ? 1 : 0));
            where += $" AND ({AssetQuantityEvidence(filter)}";
            if (!filter.QuantityRecordsOnly)
            {
                where += $" OR EXISTS(SELECT 1 FROM Flows WHERE commit_id=o.commit_id{leg} AND currency=$assetCurrency)";
                if (relatedFlows is not null)
                    where += $" OR EXISTS(SELECT 1 FROM ({relatedFlows}) x JOIN Flows f ON f.commit_id=x.derived_commit WHERE f.currency=$assetCurrency{leg})";
            }
            where += ")";
            return;
        }
        // Narrow at the immutable quantity itself. Do not match an item with the
        // same number, a different wallet, or a flow on a neighbouring commit.
        var quantity = filter.MoneyScope switch
        {
            MoneyHistoryScope.WalletUnapplied => $"q.applied=0 AND {OriginalQuantityUnit}=1",
            MoneyHistoryScope.WalletUnknownUnit => $"{OriginalQuantityUnit} IS NULL",
            MoneyHistoryScope.WalletBaselines => $"q.applied=1 AND q.before_qty IS NULL AND {OriginalQuantityUnit}=1",
            MoneyHistoryScope.WalletCompared => $"q.applied=1 AND q.before_qty IS NOT NULL AND {OriginalQuantityUnit}=1",
            _ => null
        };
        if (quantity is not null)
        {
            if (filter.GapsOnly) where += $" AND ({WalletGap})";
            where += $"""
                 AND EXISTS(SELECT 1 FROM QuantityChanges q WHERE q.commit_id=o.commit_id
                    AND q.domain=$domain AND q.asset=$filterAsset AND {quantity})
                """;
            return;
        }
        if (filter.MoneyScope == MoneyHistoryScope.WalletEvidence)
        {
            where += filter.GapsOnly ? $" AND ({WalletGap})" : $"""
                 AND (({WalletGap}) OR EXISTS(SELECT 1 FROM Flows WHERE commit_id=o.commit_id{leg} AND currency=1)
                    OR {WalletQuantityEvidence})
                """;
            return;
        }
        where += $" AND (EXISTS(SELECT 1 FROM QuantityChanges WHERE commit_id=o.commit_id{leg}) OR EXISTS(SELECT 1 FROM Flows WHERE commit_id=o.commit_id{leg})";
        if (relatedFlows is not null)
            where += $" OR EXISTS(SELECT 1 FROM ({relatedFlows}) x JOIN Flows f ON f.commit_id=x.derived_commit WHERE 1=1{leg})";
        if (filter.ItemId is null) where += " OR EXISTS(SELECT 1 FROM Decisions WHERE commit_id=o.commit_id AND domain=$domain)";
        where += ")";
    }
}
