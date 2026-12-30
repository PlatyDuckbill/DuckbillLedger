using System.Text.Json;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // Match only the classified legs on the specified originals. A linked
    // quantity parent is evidence of the transaction, not a second payment.
    // Grouped activities include the same contributions from their members.
    private static Dictionary<long,MoneySourceRow>? SelectedMoneyByCommit(SqliteConnection db,
        HistoryFilter filter,long fence,IEnumerable<long> commits)
    {
        if (!OneDirection(filter) && (filter.MoneyScope is not (MoneyHistoryScope.SourceWithEstimates or MoneyHistoryScope.ConfirmedSource)
            || filter.Cause is null)) return null;
        var cause = filter.Cause ?? FlowCause.Unspecified; // One direction adds up every source.
        using var cmd = SqliteRuntime.Command(db, $"""
            SELECT o.commit_id,{WalletClassifiedColumns}
            FROM json_each($ids) selected
            CROSS JOIN Observations o ON o.commit_id=selected.value
            CROSS JOIN Flows f ON f.commit_id=o.commit_id
            WHERE o.commit_id<=$fence AND {SelectedMoneyLeg(filter)}
            GROUP BY o.commit_id
            """, ("$ids",JsonSerializer.Serialize(commits)), ("$fence",fence), ("$domain",filter.Domain),
                ("$filterAsset",LedgerKeys.Asset(filter.ExactAsset!.Value)), ("$cause",(int)cause));
        using var rows=cmd.ExecuteReader();
        var contributions=new Dictionary<long,MoneySourceRow>();
        while (rows.Read())
            contributions.Add(rows.GetInt64(0),new(cause,rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetInt64(4)) { Group = filter.Group });
        return contributions;
    }

    private static string SelectedMoneyLeg(HistoryFilter filter) =>
        $"f.domain {WithSales} AND f.asset=$filterAsset {WalletFlowSelection(filter,"f")}" + (filter.Cause is null ? "" : $" AND {WalletCauseColumn}{CauseMatch(filter)}");

    /// <summary>Summarize the classified originals in the entire source filter,
    /// without charging the same movement to a quantity parent or a receipt log.</summary>
    public Task<SourceGilReview> SourceGilAsync(HistoryFilter filter,long fence,Guid dataset,
        Guid revision,CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter);
        if (filter.MoneyScope is not (MoneyHistoryScope.ConfirmedSource or MoneyHistoryScope.SourceWithEstimates)
            || filter.Cause is not { } cause || fence<0)
            throw new ArgumentException("Select a wallet source at a saved snapshot.");
        return ReadAsync(db =>
        {
            if (LedgerSchema.Validate(db,Character,Purpose)!=dataset || Revision(db)!=revision)
                throw new InvalidOperationException("The ledger changed. Refresh the selected source.");
            HistoryFence(db,fence);
            var (where,parameters)=ObservationBounds(filter,fence,calendarBounded:true);
            parameters.Add(("$domain",filter.Domain));
            parameters.Add(("$filterAsset",LedgerKeys.Asset(filter.ExactAsset!.Value)));
            parameters.Add(("$cause",(int)cause));
            parameters.Add(("$limit",IGilReview.MaximumPerDirection));
            // ValidateFilter already requires the same recorded cause and
            // currency when a statistics selection is present. The matched leg
            // supplies the evidence directly, even in a multi-bonus original.
            if (filter.QuantityRecordsOnly) where+=" AND "+WalletQuantityEvidence;
            using var cmd=SqliteRuntime.Command(db,$"""
                WITH {SummaryBucket},
                entries(id,stamp,ci,ce,ei,ee) AS MATERIALIZED (
                    SELECT o.commit_id,o.observed,{WalletClassifiedColumns}
                    FROM {CalendarLegs(db,false,null,filter.Domain,fence)}
                    WHERE {where} AND {SelectedMoneyLeg(filter)}
                    GROUP BY o.commit_id
                ),
                income AS (SELECT * FROM entries WHERE ci+ei>0 ORDER BY ci+ei DESC,stamp DESC,id DESC LIMIT $limit),
                expense AS (SELECT * FROM entries WHERE ce+ee>0 ORDER BY ce+ee DESC,stamp DESC,id DESC LIMIT $limit)
                SELECT 0 AS side,count(*) AS id,0 AS stamp,
                    coalesce(sum(ci),0),coalesce(sum(ce),0),coalesce(sum(ei),0),coalesce(sum(ee),0),
                    count(*) FILTER (WHERE ci+ei>0),count(*) FILTER (WHERE ce+ee>0) FROM entries
                UNION ALL SELECT 1,id,stamp,ci,ce,ei,ee,0,0 FROM income
                UNION ALL SELECT 2,id,stamp,ci,ce,ei,ee,0,0 FROM expense
                """,parameters.ToArray());
            using var rows=cmd.ExecuteReader();
            var up=new List<SourceGilRecord>();
            var down=new List<SourceGilRecord>();
            long count=0,increases=0,decreases=0;
            var total=new MoneySourceRow(cause,0,0,0,0) { Group = filter.Group };
            while (rows.Read())
            {
                var side=rows.GetInt32(0);
                var amount=new MoneySourceRow(cause,rows.GetInt64(3),rows.GetInt64(4),rows.GetInt64(5),rows.GetInt64(6)) { Group = filter.Group };
                if (side==0)
                {
                    count=rows.GetInt64(1); total=amount;
                    increases=rows.GetInt64(7); decreases=rows.GetInt64(8);
                }
                else (side==1?up:down).Add(new(rows.GetInt64(1),At(rows.GetInt64(2)),amount));
            }
            return new SourceGilReview(dataset,revision,fence,filter,count,increases,decreases,total,
                [..up.OrderByDescending(r=>r.Amount.Income(true)).ThenByDescending(r=>r.ObservedAt).ThenByDescending(r=>r.Commit)],
                [..down.OrderByDescending(r=>r.Amount.Expense(true)).ThenByDescending(r=>r.ObservedAt).ThenByDescending(r=>r.Commit)]);
        },cancellationToken);
    }
}
