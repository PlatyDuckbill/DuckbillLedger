using System.Text.Json;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    internal const int FilterCandidateLimit = 4096;

    /// <summary>An optional, bounded superset only. Original predicates remain authoritative.
    /// Common filters fall back before collecting an entire matching history.</summary>
    internal static string? FilterCandidates(SqliteConnection db, HistoryFilter filter, long fence, bool includeParents)
    {
        var observationSelector = filter.ItemId is null && filter.Domain is null;
        if (observationSelector && !filter.GapsOnly && filter.Confidence is null) return null;
        var leg = "commit_id<=$candidateFence";
        var parameters = new List<(string, object?)> { ("$candidateFence", fence) };
        if (filter.ItemId is { } item) { leg += " AND item_id=$candidateItem"; parameters.Add(("$candidateItem", (long)item)); }
        if (SelectedAsset(filter) is { } asset) { leg += " AND asset=$candidateAsset"; parameters.Add(("$candidateAsset", LedgerKeys.Asset(asset))); }
        if (filter.Domain is { } domain) { leg += " AND domain IN($candidateDomain,'personal'||substr($candidateDomain,10))"; parameters.Add(("$candidateDomain", domain)); }
        string? observationIndex = null;
        if (observationSelector)
        {
            // Gaps are properties of the root. Combining confidence with this seed could
            // omit a gapped parent whose effective confidence comes from another record.
            if (filter.GapsOnly) { observationIndex = "ix_history_gap"; leg += " AND has_gap=1"; }
            else { observationIndex = "ix_history_confidence"; leg += " AND confidence=$candidateConfidence"; parameters.Add(("$candidateConfidence", (int)filter.Confidence!.Value)); }
            if (!HasFilterIndex(db, observationIndex)) return null;
        }
        var ids = new HashSet<long>(); var flows = new HashSet<long>(); var seen = 0;
        foreach (var table in observationSelector ? new[] { "Observations" } : new[] { "QuantityChanges", "Flows", "Decisions" })
        {
            // Decisions carry locations, not item identities. Never map decision-only matches
            // to a derived observation's quantity parent: only matching flow legs can do that.
            var walletDecisions = table == "Decisions" && filter.MoneyScope == MoneyHistoryScope.WalletEvidence;
            if (table == "Decisions" && filter.ItemId is not null && !walletDecisions) continue;
            var index = observationIndex;
            if (!observationSelector && (filter.ItemId is null || filter.Domain is null) && table != "Decisions")
                index = table == "QuantityChanges" ? filter.ItemId is null ? "ix_quantity_domain" : "ix_quantity_item"
                    : filter.ItemId is null ? "ix_flow_domain" : "ix_flow_item";
            var hint = index is not null && HasFilterIndex(db, index) ? " INDEXED BY " + index : "";
            var predicate = walletDecisions ? "commit_id<=$candidateFence AND domain IN($candidateDomain,'*') AND message<>'applied'" : leg;
            using var command = SqliteRuntime.Command(db, $"SELECT commit_id FROM {table}{hint} WHERE {predicate} LIMIT $candidateLimit", parameters.ToArray());
            command.Parameters.AddWithValue("$candidateLimit", FilterCandidateLimit + 1 - seen);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (++seen > FilterCandidateLimit) return null;
                var id = rows.GetInt64(0); ids.Add(id);
                if (table == "Flows" || observationSelector && !filter.GapsOnly) flows.Add(id);
            }
        }
        if (includeParents && flows.Count > 0)
        {
            // d is addressed by commit PK, including on read-only legacy DBs without the
            // optional expression indexes. Reuse every persisted link-proof condition.
            using var command = SqliteRuntime.Command(db, $"{ActivityLinks} AND d.commit_id IN(SELECT value FROM json_each($candidateFlows))",
                ("$fence", fence), ("$candidateFlows", JsonSerializer.Serialize(flows)));
            using var rows = command.ExecuteReader();
            while (rows.Read()) ids.Add(rows.GetInt64(1));
        }
        return JsonSerializer.Serialize(ids);
    }

    private static bool HasFilterIndex(SqliteConnection db, string name) => SqliteRuntime.Long(db,
        "SELECT count(*) FROM sqlite_master WHERE type='index' AND name=$candidateIndex", ("$candidateIndex", name)) == 1;

    private static void ApplyFilterCandidates(SqliteConnection db, HistoryFilter filter, long fence, bool includeParents,
        ref string where, List<(string, object?)> parameters)
    {
        var candidates = FilterCandidates(db, filter, fence, includeParents);
        if (candidates is null) return;
        where += " AND o.commit_id IN(SELECT value FROM json_each($candidateIds))";
        parameters.Add(("$candidateIds", candidates));
    }
}
