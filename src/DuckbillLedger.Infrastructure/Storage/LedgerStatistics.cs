using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    public const int StatisticsWindowPeriods = 128;

    public Task<StatisticsPage> StatisticsAsync(HistoryFilter filter, StatisticsPeriod period, TimeZoneInfo timeZone,
        StatisticsCursor? cursor = null, DateTimeOffset? windowToUtc = null, long? fence = null,
        Guid? dataset = null, Guid? revision = null, int pageSize = 200, CancellationToken cancellationToken = default)
        => StatisticsCoreAsync(filter, period, timeZone, cursor, windowToUtc, fence, dataset, revision, pageSize,
            null, null, null, cancellationToken);

    private Task<StatisticsPage> StatisticsCoreAsync(HistoryFilter filter, StatisticsPeriod period, TimeZoneInfo timeZone,
        StatisticsCursor? cursor, DateTimeOffset? windowToUtc, long? fence, Guid? dataset, Guid? revision, int pageSize,
        AssetKey? exactAsset, bool? exactCurrency, FlowCause? exactCause, CancellationToken cancellationToken)
    {
        ValidateFilter(filter); ArgumentNullException.ThrowIfNull(timeZone);
        if (!Enum.IsDefined(period) || pageSize is < 1 or > 200 || fence < 0 ||
            cursor is not null && (cursor.FromTicks < filter.Range.FromUtc.UtcTicks || !LedgerKeys.ParseAsset(cursor.Asset).IsValid || !Enum.IsDefined(cursor.Cause)))
            throw new ArgumentException("Invalid statistics request.");
        var end = (windowToUtc ?? filter.Range.ToUtc).ToUniversalTime();
        if (end <= filter.Range.FromUtc || end > filter.Range.ToUtc) throw new ArgumentException("Statistics window is outside the filter.");
        var buckets = StatisticsBuckets(filter.Range.FromUtc, end, period, timeZone);
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Statistics source changed; refresh the query.");
            var maximum = HistoryFence(db, fence);
            var (where, values) = Where(filter, maximum, db, calendarBounded: true);
            if (filter.ItemId is not null) where += " AND f.item_id=$item";
            if (SelectedAsset(filter) is not null) where += " AND f.asset=$filterAsset";
            if (filter.Domain is not null) where += $" AND f.domain {WithSales}";
            if (filter.Cause is not null) where += " AND coalesce(json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause'),0)" + CauseMatch(filter);
            if (filter.UnresolvedMoneyOnly) where += $" AND {MoneyUnresolvedSelection(db)}";
            where += WalletFlowSelection(filter, "f") + StatisticsLeg(filter, "f", "o") + AssetUnitLeg(filter, "f");
            if (exactAsset is { } asset) { where += " AND f.asset=$exactAsset"; values.Add(("$exactAsset", LedgerKeys.Asset(asset))); }
            if (filter.ItemId is null && exactAsset is { } trendAsset)
            { where += " AND f.item_id=$trendItem"; values.Add(("$trendItem", (long)trendAsset.Id)); }
            if (exactCurrency is { } currency) { where += " AND f.currency=$exactCurrency"; values.Add(("$exactCurrency", currency ? 1 : 0)); }
            if (exactCause is { } causeFilter)
            { where += " AND coalesce(json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause'),0)=$exactCause"; values.Add(("$exactCause", (int)causeFilter)); }
            values.Add(("$buckets", JsonSerializer.Serialize(buckets))); values.Add(("$limit", pageSize + 1));
            var continuation = "1=1";
            if (cursor is not null)
            {
                continuation = """
                    (start<$start OR (start=$start AND currency<$currency) OR
                    (start=$start AND currency=$currency AND asset>$asset) OR
                    (start=$start AND currency=$currency AND asset=$asset AND cause>$cause))
                    """;
                values.Add(("$start", cursor.FromTicks)); values.Add(("$currency", cursor.IsCurrency ? 1 : 0));
                values.Add(("$asset", cursor.Asset)); values.Add(("$cause", (int)cursor.Cause));
            }
            // The same verified/confirmed financial legs as DashboardAsync, with estimated and
            // unresolved evidence shown separately. A linked interpretation replaces the raw
            // unknown leg only for presentation; no balances or original records are rewritten.
            var sql = $"""
                WITH {CalendarBucketsSql}, eligible AS MATERIALIZED (
                    SELECT b.start,b.finish,f.asset,f.name,f.currency,f.kind,f.quantity,f.verified,f.confidence,f.outflow,
                        coalesce(json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause'),0) cause
                    FROM {CalendarLegs(db, false, filter.ItemId ?? exactAsset?.Id, filter.Domain, maximum)}
                    WHERE {where} AND {MoneyUnreplacedFlow(db)}
                ), totals AS (
                    SELECT start,finish,asset,max(name) name,currency,cause,
                        {StatisticsSum(2, 0)}, {StatisticsSum(2, 1)}, {StatisticsSum(2, 3, 0)}, {StatisticsSum(2, 3, 1)},
                        {StatisticsSum(1, 0)}, {StatisticsSum(1, 1)}, {StatisticsSum(1, 3, 0)}, {StatisticsSum(1, 3, 1)},
                        sum(CASE WHEN verified=0 OR confidence NOT IN(1,2) OR kind=4 THEN 1 ELSE 0 END) unresolved,
                        sum(CASE WHEN kind=2 THEN 1 ELSE 0 END) transfers
                    FROM eligible GROUP BY start,finish,asset,currency,cause
                ) SELECT * FROM totals WHERE {continuation}
                  ORDER BY start DESC,currency DESC,asset,cause LIMIT $limit
                """;
            using var command = SqliteRuntime.Command(db, sql, values.ToArray());
            using var rows = command.ExecuteReader(); var result = ImmutableArray.CreateBuilder<PeriodFlowRow>();
            while (rows.Read())
            {
                var cause = (FlowCause)rows.GetInt32(5);
                if (!Enum.IsDefined(cause)) throw new InvalidDataException("Unsupported stored cause in statistics.");
                var fromUtc = At(rows.GetInt64(0)); var toUtc = At(rows.GetInt64(1));
                result.Add(new(fromUtc, toUtc, LedgerKeys.ParseAsset(rows.GetString(2)), rows.GetString(3), rows.GetInt32(4) != 0,
                    cause, new(rows.GetInt64(6), rows.GetInt64(7), rows.GetInt64(8), rows.GetInt64(9)),
                    new(rows.GetInt64(10), rows.GetInt64(11), rows.GetInt64(12), rows.GetInt64(13)), rows.GetInt64(14), rows.GetInt64(15),
                    TimeZoneInfo.ConvertTime(fromUtc, timeZone), TimeZoneInfo.ConvertTime(toUtc, timeZone)));
            }
            var more = result.Count > pageSize; if (more) result.RemoveAt(pageSize);
            var last = result.Count > 0 ? result[^1] : null;
            var windowFrom = At(buckets.Min(b => b[0]));
            return new StatisticsPage(actualDataset, actualRevision, maximum, period, timeZone.Id, windowFrom, end, result.ToImmutable(),
                more && last is not null ? new(last.FromUtc.UtcTicks, last.IsCurrency, LedgerKeys.Asset(last.Asset), last.Cause) : null,
                windowFrom > filter.Range.FromUtc ? windowFrom : null, timeZone.ToSerializedString(),
                TimeZoneInfo.ConvertTime(windowFrom, timeZone), TimeZoneInfo.ConvertTime(end, timeZone));
        }, cancellationToken);
    }

    public async Task<FlowTrendSnapshot> FlowTrendAsync(HistoryFilter filter, AssetKey asset, bool isCurrency, FlowCause cause,
        StatisticsPeriod period, TimeZoneInfo timeZone, DateTimeOffset? windowToUtc = null, long? fence = null,
        Guid? dataset = null, Guid? revision = null, CancellationToken cancellationToken = default)
    {
        if (!asset.IsValid || !Enum.IsDefined(cause)) throw new ArgumentException("Invalid flow trend selection.");
        var page = await StatisticsCoreAsync(filter, period, timeZone, null, windowToUtc, fence, dataset, revision, 200,
            asset, isCurrency, cause, cancellationToken).ConfigureAwait(false);
        // One exact selection produces at most one row per calendar interval, regardless of
        // how many other assets occupy the ordinary statistics page.
        if (page.Next is not null) throw new InvalidDataException("Flow trend exceeded its calendar bounds.");
        var existing = page.Rows.ToDictionary(row => row.FromUtc.UtcTicks);
        var name = page.Rows.IsEmpty ? $"{asset.Namespace} {asset.Id}" : page.Rows[0].Name;
        var zero = new PeriodAmounts(0, 0, 0, 0);
        var points = StatisticsBuckets(page.WindowFromUtc, page.WindowToUtc, period, timeZone).OrderBy(b => b[0]).Select(b =>
        {
            if (existing.TryGetValue(b[0], out var row)) return new FlowTrendPoint(row, true);
            var from = At(b[0]); var to = At(b[1]);
            return new FlowTrendPoint(new(from, to, asset, name, isCurrency, cause, zero, zero, 0, 0,
                TimeZoneInfo.ConvertTime(from, timeZone), TimeZoneInfo.ConvertTime(to, timeZone)), false);
        }).ToImmutableArray();
        cancellationToken.ThrowIfCancellationRequested();
        return new(filter, page, asset, isCurrency, cause, name, points);
    }

    private static string StatisticsSum(int confidence, int kind, int? outflow = null) =>
        $"sum(CASE WHEN verified=1 AND confidence={confidence} AND kind={kind}" +
        (outflow is { } direction ? $" AND outflow={direction}" : "") + " THEN quantity ELSE 0 END)";

    internal static long[][] StatisticsBuckets(DateTimeOffset from, DateTimeOffset to, StatisticsPeriod period, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(to.AddTicks(-1), zone).Date;
        local = period switch
        {
            StatisticsPeriod.Month => new(local.Year, local.Month, 1),
            StatisticsPeriod.Week => local.AddDays(-(((int)local.DayOfWeek + 6) % 7)), _ => local,
        };
        var result = new List<long[]>();
        for (var count = 0; count < StatisticsWindowPeriods; count++)
        {
            var start = Boundary(local, zone); DateTimeOffset finish;
            try { finish = Boundary(Shift(local, period, 1), zone); }
            catch (ArgumentOutOfRangeException) { finish = DateTimeOffset.MaxValue; }
            var clippedStart = start < from ? from : start; var clippedFinish = finish > to ? to : finish;
            if (clippedStart < clippedFinish) result.Add([clippedStart.UtcTicks, clippedFinish.UtcTicks]);
            if (start <= from) break;
            try { local = Shift(local, period, -1); } catch (ArgumentOutOfRangeException) { break; }
        }
        if (result.Count == 0) throw new ArgumentException("No calendar interval in the requested range.");
        return result.ToArray();
    }

    private static DateTime Shift(DateTime local, StatisticsPeriod period, int count) => period switch
    { StatisticsPeriod.Month => local.AddMonths(count), StatisticsPeriod.Week => local.AddDays(7 * count), _ => local.AddDays(count) };
    private static DateTimeOffset Boundary(DateTime date, TimeZoneInfo zone)
        => MoneyPeriods.LocalBoundary(date, zone);
}
