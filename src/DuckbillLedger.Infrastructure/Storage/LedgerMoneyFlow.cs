using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // Share the same half-open bucket plan for a single summary and for the chart.
    // A short range must not visit every wallet record. A sparse wallet can instead
    // use the domain index. Both paths still check the same frozen commit and unit.
    // Sales of the retainers are income of the same character in a place beside its wallet (MarketSales.Place).
    // Only flows are saved there. Every other place has no such twin, so the condition does not change for it.
    internal const string WithSales = "IN($domain,'personal'||substr($domain,10))";
    private const string SummaryBucket = "buckets AS (SELECT $from AS start,$to AS finish)";

    private static string WalletQuantitiesSql(Microsoft.Data.Sqlite.SqliteConnection db,
        string buckets, string domain, long fence) => $"""
        WITH {buckets}, typed AS MATERIALIZED (
            SELECT b.start,q.before_qty,q.after_qty,q.applied,{OriginalQuantityUnit} currency
            FROM {CalendarLegs(db, true, null, domain, fence, money: true)}
            WHERE o.commit_id<=$fence AND q.domain=$domain AND q.asset=$asset
        )
        SELECT start,sum(CASE WHEN currency=1 AND applied=1 AND before_qty IS NOT NULL THEN after_qty-before_qty END),
            sum(CASE WHEN currency=1 AND applied=1 AND before_qty IS NOT NULL THEN 1 ELSE 0 END),
            sum(CASE WHEN currency=1 AND applied=1 AND before_qty IS NULL THEN 1 ELSE 0 END),
            sum(CASE WHEN currency=1 AND applied=0 THEN 1 ELSE 0 END),
            sum(CASE WHEN currency IS NULL THEN 1 ELSE 0 END)
        FROM typed GROUP BY start
        """;

    private const string WalletClassifiedColumns = """
        sum(CASE WHEN f.confidence=2 AND f.kind=0 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN f.confidence=2 AND f.kind=1 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN f.confidence=1 AND f.kind=0 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN f.confidence=1 AND f.kind=1 THEN f.quantity ELSE 0 END)
        """;

    private const string WalletAmountColumns = $"""
        {WalletClassifiedColumns},
        sum(CASE WHEN {MoneyUnresolvedKinds} AND f.outflow=0 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN {MoneyUnresolvedKinds} AND f.outflow=1 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN f.kind=2 AND f.confidence IN(1,2) AND f.outflow=0 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN f.kind=2 AND f.confidence IN(1,2) AND f.outflow=1 THEN f.quantity ELSE 0 END),
        sum(CASE WHEN f.sold=1 AND f.kind IN(0,1) THEN CASE WHEN f.kind=0 THEN f.quantity ELSE -f.quantity END ELSE 0 END)
        """;

    private const string WalletCauseColumn = """
        CASE WHEN f.kind IN(0,1) AND f.confidence IN(1,2)
            THEN coalesce(CASE WHEN f.ordinal=0 THEN json_extract(o.payload,'$.Flows[0].Cause')
                ELSE json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause') END,0) END
        """;

    // Only these small values are grouped. Grouping the joined rows directly would
    // also carry every original through the sort.
    private const string WalletLegColumns = $"{WalletCauseColumn} AS cause,f.kind,f.confidence,f.quantity,f.outflow,f.domain<>$domain AS sold";

    public Task<MoneyFlowSnapshot> MoneyFlowAsync(HistoryRange range, long? fence = null,
        Guid? dataset = null, Guid? revision = null, CancellationToken cancellationToken = default)
    {
        if (!range.IsValid || fence < 0) throw new ArgumentException("Invalid money flow range/fence.");
        return ReadAsync(db =>
        {
            var actual = LedgerSchema.Validate(db, Character, Purpose); var rev = Revision(db);
            if (dataset is not null && actual != dataset || revision is not null && rev != revision)
                throw new InvalidOperationException("Money flow source changed; refresh the query.");
            var available = LedgerWriter.MaximumCommit(db);
            if (fence > available) throw new ArgumentException("Money flow fence is beyond the saved ledger.");
            var maximum = fence ?? available;
            var wallet = new LedgerDomain("character", Character.ContentId, 2000);
            var gil = LedgerKeys.Asset(new(AssetNamespace.Item, 1));
            (string, object?)[] values = [("$from", range.FromUtc.UtcTicks), ("$to", range.ToUtc.UtcTicks),
                ("$fence", maximum), ("$domain", wallet.ToString()), ("$asset", gil)];
            var domain = wallet.ToString();
            var sources = ImmutableArray.CreateBuilder<MoneySourceRow>();
            long unknownIn = 0, unknownOut = 0, movedIn = 0, movedOut = 0, sold = 0;
            // Unknown legs use a separate NULL group. An explicit Unspecified
            // classified source remains zero and must not be merged into it.
            using (var cmd = SqliteRuntime.Command(db, $"""
                WITH {SummaryBucket}, legs AS MATERIALIZED (
                SELECT {WalletLegColumns}
                FROM {CalendarLegs(db, false, null, domain, maximum, money: true)}
                WHERE o.commit_id<=$fence AND f.domain {WithSales} AND f.asset=$asset AND f.currency=1 AND f.verified=1
                    AND ((f.confidence IN(1,2) AND f.kind IN(0,1,2)) OR ({MoneyUnresolvedKinds} AND {MoneyUnreplacedFlow(db)})))
                SELECT cause,{WalletAmountColumns} FROM legs f GROUP BY cause ORDER BY cause
                """, values))
            using (var rows = cmd.ExecuteReader()) while (rows.Read())
            {
                if (rows.IsDBNull(0))
                {
                    unknownIn = rows.GetInt64(5); unknownOut = rows.GetInt64(6); movedIn = rows.GetInt64(7); movedOut = rows.GetInt64(8);
                    continue;
                }
                var cause = (FlowCause)rows.GetInt32(0); sold += rows.GetInt64(9);
                if (!Enum.IsDefined(cause)) throw new InvalidDataException("Unsupported money source.");
                sources.Add(new(cause, rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4)));
            }
            long? net = null; long baselines = 0, unapplied = 0, unproven = 0;
            using (var cmd = SqliteRuntime.Command(db, WalletQuantitiesSql(db, SummaryBucket, domain, maximum), values))
            using (var row = cmd.ExecuteReader()) if (row.Read())
            {
                net = row.IsDBNull(1) ? null : row.GetInt64(1);
                baselines = row.GetInt64(3); unapplied = row.GetInt64(4); unproven = row.GetInt64(5);
            }
            // The amounts on both sides of a gap say whether something is missing. Without a later one nothing was played since.
            long gaps = 0, settled = 0;
            using (var cmd = SqliteRuntime.Command(db, $"""
                WITH {SummaryBucket}, lost AS MATERIALIZED (
                    SELECT o.commit_id FROM {CalendarGaps(db, maximum)} WHERE o.commit_id<=$fence AND {WalletGap}),
                sides AS (SELECT
                    (SELECT q.after_qty FROM QuantityChanges q WHERE q.domain=$domain AND q.asset=$asset AND q.applied=1 AND q.commit_id<l.commit_id ORDER BY q.commit_id DESC LIMIT 1) before,
                    (SELECT q.after_qty FROM QuantityChanges q WHERE q.domain=$domain AND q.asset=$asset AND q.applied=1 AND q.commit_id>l.commit_id AND q.commit_id<=$fence ORDER BY q.commit_id LIMIT 1) after
                    FROM lost l)
                SELECT count(*),coalesce(sum(CASE WHEN before IS NOT NULL AND (after IS NULL OR after=before) THEN 1 ELSE 0 END),0) FROM sides
                """, values))
            using (var row = cmd.ExecuteReader()) if (row.Read()) { gaps = row.GetInt64(0); settled = row.GetInt64(1); }
            long? balance = null; DomainCoverage? coverage = null; DateTimeOffset? balanceAt = null;
            // Mutable current holdings may already be newer than the selected fence. In that
            // race show unknown; never relabel a later value as belonging to an older snapshot.
            using (var cmd = SqliteRuntime.Command(db, """
                SELECT h.quantity,d.coverage,h.observed FROM Holdings h JOIN Domains d ON d.domain=h.domain
                WHERE h.domain=$domain AND h.asset=$asset AND h.currency=1 AND h.last_commit<=$fence AND d.last_commit<=$fence
                """, values))
            using (var row = cmd.ExecuteReader()) if (row.Read())
            { balance = row.GetInt64(0); coverage = (DomainCoverage)row.GetInt32(1); balanceAt = At(row.GetInt64(2)); }
            return new MoneyFlowSnapshot(actual, rev, maximum, range, wallet, balance, coverage, balanceAt,
                sources.ToImmutable(), net, unknownIn, unknownOut, baselines, unapplied, gaps, unproven) { MovedIn = movedIn, MovedOut = movedOut, PaidToRetainers = sold, SettledGaps = settled };
        }, cancellationToken);
    }
}
