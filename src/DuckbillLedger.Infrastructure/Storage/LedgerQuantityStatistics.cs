using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    public Task<QuantityStatisticsPage> QuantityStatisticsAsync(HistoryFilter filter, StatisticsPeriod period, TimeZoneInfo timeZone,
        QuantityStatisticsCursor? cursor = null, DateTimeOffset? windowToUtc = null, long? fence = null,
        Guid? dataset = null, Guid? revision = null, int pageSize = 200, CancellationToken cancellationToken = default)
    {
        ValidateFilter(filter); ArgumentNullException.ThrowIfNull(timeZone);
        if (!Enum.IsDefined(period) || pageSize is < 1 or > 200 || fence < 0 ||
            cursor is not null && (cursor.FromTicks < filter.Range.FromUtc.UtcTicks || !LedgerKeys.ParseAsset(cursor.Asset).IsValid))
            throw new ArgumentException("Invalid quantity statistics request.");
        var end = (windowToUtc ?? filter.Range.ToUtc).ToUniversalTime();
        if (end <= filter.Range.FromUtc || end > filter.Range.ToUtc) throw new ArgumentException("Quantity statistics window is outside the filter.");
        var buckets = StatisticsBuckets(filter.Range.FromUtc, end, period, timeZone);
        var start = At(buckets.Min(bucket => bucket[0]));
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Quantity statistics source changed; refresh the query.");
            var maximum = HistoryFence(db, fence);
            var (where, values) = Where(filter, maximum, db, calendarBounded: true);
            if (filter.ItemId is not null) where += " AND q.item_id=$item";
            if (SelectedAsset(filter) is not null) where += " AND q.asset=$filterAsset";
            if (filter.Domain is not null) where += " AND q.domain=$domain";
            values.Add(("$coverageDomain", filter.Domain)); values.Add(("$buckets", JsonSerializer.Serialize(buckets))); values.Add(("$limit", pageSize + 1));
            var continuation = "1=1";
            if (cursor is not null)
            {
                continuation = "(start<$lastStart OR (start=$lastStart AND asset>$lastAsset))";
                values.Add(("$lastStart", cursor.FromTicks)); values.Add(("$lastAsset", cursor.Asset));
            }
            // Historical labels come from the same immutable original payload, not current
            // Holdings. Each empty update consumes one writer ordinal even though it has no Q row.
            var wallet = WalletFilter(filter);
            var unit = wallet ? "l.currency=1 AND " : "";
            var labelFilter = wallet ? "WHERE l.currency IS NOT 0" :
                filter.AssetCurrency is not null ? "WHERE l.currency=$assetCurrency" : "";
            var unlabeledNet = wallet ? "NULL" :
                "sum(CASE WHEN l.currency IS NULL AND q.applied=1 AND q.before_qty IS NOT NULL THEN q.after_qty-q.before_qty END)";
            var gapSelection = wallet ? WalletGap : """
                o.has_gap=1 AND o.kind NOT IN('Equipment','EquipmentGap') AND ($coverageDomain IS NULL OR
                    EXISTS(SELECT 1 FROM Decisions d WHERE d.commit_id=o.commit_id AND (d.domain=$coverageDomain OR d.domain='*')) OR
                    EXISTS(SELECT 1 FROM QuantityChanges q WHERE q.commit_id=o.commit_id AND q.domain=$coverageDomain))
                """;
            var sql = $"""
                WITH {CalendarBucketsSql}, qbase AS MATERIALIZED (
                    SELECT b.start,b.finish,q.commit_id,q.ordinal,q.domain,q.asset,q.item_id,q.before_qty,q.after_qty,q.applied
                    FROM {CalendarLegs(db, true, filter.ItemId, filter.Domain, maximum)} WHERE {where}
                ), {CalendarQuantityParentsSql}, {OriginalQuantityLabelsCte}, gaps AS MATERIALIZED (
                    SELECT b.start,count(*) n FROM {CalendarGaps(db, maximum)}
                    WHERE o.commit_id<=$fence AND {gapSelection}
                    GROUP BY b.start
                ), totals AS (
                    SELECT q.start,q.finish,q.asset,coalesce(max(nullif(l.name,'')),'Item '||max(q.item_id)) name,
                        CASE WHEN count(l.currency)=count(*) AND min(l.currency)=max(l.currency) THEN max(l.currency) END currency,
                        sum(CASE WHEN l.currency=1 AND q.applied=1 AND q.before_qty IS NOT NULL THEN q.after_qty-q.before_qty END) currency_net,
                        sum(CASE WHEN {unit}q.applied=1 AND q.before_qty IS NOT NULL THEN 1 ELSE 0 END) compared,
                        sum(CASE WHEN {unit}q.applied=1 AND q.before_qty IS NULL THEN 1 ELSE 0 END) baselines,
                        sum(CASE WHEN {unit}q.applied=0 THEN 1 ELSE 0 END) unapplied,
                        count(DISTINCT q.domain) domains,max(coalesce(g.n,0)) gaps,
                        sum(CASE WHEN l.ordinal IS NULL OR l.currency IS NULL OR l.name IS NULL THEN 1 ELSE 0 END) missing,
                        sum(CASE WHEN l.currency=0 AND q.applied=1 AND q.before_qty IS NOT NULL THEN q.after_qty-q.before_qty END) item_net,
                        {unlabeledNet} unlabeled_net
                    FROM qbase q
                    LEFT JOIN labels l ON l.commit_id=q.commit_id AND l.ordinal=q.ordinal
                    LEFT JOIN gaps g ON g.start=q.start
                    {labelFilter}
                    GROUP BY q.start,q.finish,q.asset
                ) SELECT * FROM totals WHERE {continuation} ORDER BY start DESC,asset LIMIT $limit
                """;
            using var command = SqliteRuntime.Command(db, sql, values.ToArray());
            using var rows = command.ExecuteReader(); var result = ImmutableArray.CreateBuilder<QuantityPeriodRow>();
            while (rows.Read())
            {
                var fromUtc = At(rows.GetInt64(0)); var toUtc = At(rows.GetInt64(1));
                long? currency = rows.IsDBNull(5) ? null : rows.GetInt64(5);
                long? items = rows.IsDBNull(12) ? null : rows.GetInt64(12);
                long? unlabeled = rows.IsDBNull(13) ? null : rows.GetInt64(13);
                var mixed = currency.HasValue && items.HasValue || unlabeled.HasValue && (currency.HasValue || items.HasValue);
                result.Add(new(fromUtc, toUtc, TimeZoneInfo.ConvertTime(fromUtc, timeZone), TimeZoneInfo.ConvertTime(toUtc, timeZone),
                    LedgerKeys.ParseAsset(rows.GetString(2)), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetInt32(4) != 0,
                    mixed ? null : currency ?? items ?? unlabeled, rows.GetInt64(6), rows.GetInt64(7), rows.GetInt64(8), rows.GetInt64(9), rows.GetInt64(10), rows.GetInt64(11))
                    { SeparateUnits = mixed ? new(currency, items, unlabeled) : null });
            }
            var more = result.Count > pageSize; if (more) result.RemoveAt(pageSize);
            var last = result.Count > 0 ? result[^1] : null;
            return new QuantityStatisticsPage(actualDataset, actualRevision, maximum, period, timeZone.Id, timeZone.ToSerializedString(),
                start, end, TimeZoneInfo.ConvertTime(start, timeZone), TimeZoneInfo.ConvertTime(end, timeZone), result.ToImmutable(),
                more && last is not null ? new(last.FromUtc.UtcTicks, LedgerKeys.Asset(last.Asset)) : null, start > filter.Range.FromUtc ? start : null);
        }, cancellationToken);
    }
}
