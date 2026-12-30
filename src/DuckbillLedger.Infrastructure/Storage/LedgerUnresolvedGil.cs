using System.Text.Json;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // The caller controls which observations are visible. Restrict the amount
    // itself to the matching leg, even when an original has several currencies,
    // unrelated items, classified gil or an accepted later interpretation.
    private static string UnresolvedRecordAmounts(SqliteConnection db, HistoryFilter filter, string legs, string where) => $"""
        SELECT o.commit_id AS id,o.observed AS stamp,
            sum(CASE WHEN f.outflow=0 THEN f.quantity ELSE 0 END) AS plus,
            sum(CASE WHEN f.outflow=1 THEN f.quantity ELSE 0 END) AS minus
        FROM {legs}
        WHERE {where} AND f.domain=$domain AND f.asset=$filterAsset AND f.item_id=1
            AND {MoneyUnresolvedSelection(db)} {StatisticsLeg(filter, "f", "o")}
        GROUP BY o.commit_id
        """;

    private static void UnresolvedParameters(HistoryFilter filter,List<(string,object?)> parameters)
    {
        parameters.Add(("$domain",filter.Domain));
        parameters.Add(("$filterAsset",LedgerKeys.Asset(SelectedAsset(filter)!.Value)));
        if (filter.StatisticsFlow is { } leg)
        {
            parameters.Add(("$statUnit",leg.IsCurrency ? 1 : 0));
            parameters.Add(("$statCause",(int)leg.RecordedCause));
        }
    }

    private static Dictionary<long,UnresolvedGil>? UnresolvedPageAmounts(SqliteConnection db,
        HistoryFilter filter, long fence, IEnumerable<long> ids)
    {
        if (!filter.UnresolvedMoneyOnly) return null;
        var parameters = new List<(string,object?)> { ("$fence",fence), ("$ids",JsonSerializer.Serialize(ids)) };
        UnresolvedParameters(filter,parameters);
        var sql = UnresolvedRecordAmounts(db, filter,
            "json_each($ids) selected CROSS JOIN Observations o ON o.commit_id=selected.value CROSS JOIN Flows f ON f.commit_id=o.commit_id",
            "o.commit_id<=$fence");
        using var cmd = SqliteRuntime.Command(db,sql,parameters.ToArray());
        using var rows = cmd.ExecuteReader();
        var result = new Dictionary<long,UnresolvedGil>();
        while (rows.Read()) result.Add(rows.GetInt64(0),new(rows.GetInt64(2),rows.GetInt64(3)));
        return result;
    }

    public Task<UnresolvedGilReview> UnresolvedGilAsync(HistoryFilter filter, long fence, Guid dataset,
        Guid revision, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter);
        if (!filter.UnresolvedMoneyOnly || fence < 0)
            throw new ArgumentException("Select unresolved wallet records at a saved snapshot.");
        return ReadAsync(db =>
        {
            if (LedgerSchema.Validate(db,Character,Purpose) != dataset || Revision(db) != revision)
                throw new InvalidOperationException("The ledger changed. Refresh unresolved records.");
            HistoryFence(db,fence);
            // The joined leg itself satisfies the wallet, asset, unresolved
            // and statistics predicates. Do not search for it again in EXISTS.
            var (where,parameters) = ObservationBounds(filter,fence,calendarBounded:true);
            UnresolvedParameters(filter,parameters);
            if (filter.QuantityRecordsOnly) where += " AND " + WalletQuantityEvidence;
            parameters.Add(("$limit",UnresolvedGilReview.MaximumPerDirection));
            // Read all matching raw IDs, not just the visible page. Keep distinct
            // totals per commit before ranking to retain mixed-direction originals.
            // Use the same half-open date bounds and sparse-wallet plan as the
            // dashboard. Grouping directly by commit can otherwise scan the
            // entire ledger even when the selected range is empty.
            var contributions = UnresolvedRecordAmounts(db, filter,
                CalendarLegs(db, false, null, filter.Domain, fence), where);
            using var cmd = SqliteRuntime.Command(db, $"""
                WITH {SummaryBucket}, amounts AS MATERIALIZED ({contributions}),
                incoming AS (SELECT * FROM amounts WHERE plus>0 ORDER BY plus DESC,stamp DESC,id DESC LIMIT $limit),
                outgoing AS (SELECT * FROM amounts WHERE minus>0 ORDER BY minus DESC,stamp DESC,id DESC LIMIT $limit)
                SELECT 0 AS side,count(*) AS id,0 AS stamp,coalesce(sum(plus),0) AS plus,coalesce(sum(minus),0) AS minus,
                    count(*) FILTER (WHERE plus>0),count(*) FILTER (WHERE minus>0) FROM amounts
                UNION ALL SELECT 1,id,stamp,plus,minus,0,0 FROM incoming
                UNION ALL SELECT 2,id,stamp,plus,minus,0,0 FROM outgoing
                """,parameters.ToArray());
            using var rows = cmd.ExecuteReader();
            var up = new List<UnresolvedGilRecord>();
            var down = new List<UnresolvedGilRecord>();
            long records = 0, increases = 0, decreases = 0;
            UnresolvedGil total = default;
            while (rows.Read())
            {
                var side = rows.GetInt32(0);
                var amount = new UnresolvedGil(rows.GetInt64(3),rows.GetInt64(4));
                if (side == 0)
                {
                    records = rows.GetInt64(1); total = amount;
                    increases = rows.GetInt64(5); decreases = rows.GetInt64(6);
                }
                else (side == 1 ? up : down).Add(new(rows.GetInt64(1),At(rows.GetInt64(2)),amount));
            }
            return new UnresolvedGilReview(dataset,revision,fence,filter,records,increases,decreases,total,
                [..up.OrderByDescending(r=>r.Amount.Increase).ThenByDescending(r=>r.ObservedAt).ThenByDescending(r=>r.Commit)],
                [..down.OrderByDescending(r=>r.Amount.Decrease).ThenByDescending(r=>r.ObservedAt).ThenByDescending(r=>r.Commit)]);
        },cancellationToken);
    }
}
