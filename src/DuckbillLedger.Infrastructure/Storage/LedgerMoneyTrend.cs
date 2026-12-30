using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    private const string MoneyUnresolvedKinds = "(f.kind=4 OR f.confidence NOT IN(1,2))";

    private static string MoneyUnresolvedSelection(Microsoft.Data.Sqlite.SqliteConnection db) =>
        $"f.currency=1 AND f.verified=1 AND {MoneyUnresolvedKinds} AND {MoneyUnreplacedFlow(db)}";

    private static string MoneyUnreplacedFlow(Microsoft.Data.Sqlite.SqliteConnection db, string fence = "$fence")
    {
        var index = HasActivityIndexes(db, false) ? "INDEXED BY ix_cause_parent" : "";
        return $"""
            (f.kind<>4 OR NOT EXISTS(
                SELECT 1 FROM Observations derived {index}
                WHERE derived.source='character-causes/v1' AND derived.commit_id<={fence}
                    AND json_extract(derived.payload,'$.Flows[0].QuantityObservation')=+o.stable_id
                    AND (SELECT sum(replacement.quantity) FROM Flows replacement WHERE replacement.commit_id=derived.commit_id
                        AND replacement.verified=1 AND replacement.domain=f.domain AND replacement.asset=f.asset
                        AND replacement.currency=f.currency AND replacement.outflow=f.outflow)=f.quantity))
            """;
    }

    public Task<MoneyTrendSnapshot> MoneyTrendAsync(HistoryRange range, StatisticsPeriod period, TimeZoneInfo timeZone,
        DateTimeOffset? windowToUtc = null, long? fence = null, Guid? dataset = null, Guid? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (!range.IsValid || !Enum.IsDefined(period) || fence < 0) throw new ArgumentException("Invalid money trend request.");
        var end = (windowToUtc ?? range.ToUtc).ToUniversalTime();
        if (end <= range.FromUtc || end > range.ToUtc) throw new ArgumentException("Money trend window is outside the range.");
        var buckets = StatisticsBuckets(range.FromUtc, end, period, timeZone);
        var start = At(buckets.Min(b => b[0]));
        return ReadAsync(db =>
        {
            var actual = LedgerSchema.Validate(db, Character, Purpose); var rev = Revision(db);
            if (dataset is not null && actual != dataset || revision is not null && rev != revision)
                throw new InvalidOperationException("Money trend source changed; refresh it.");
            var available = LedgerWriter.MaximumCommit(db);
            if (fence > available) throw new ArgumentException("Money trend fence is beyond the saved ledger.");
            var maximum = fence ?? available;
            var wallet = new LedgerDomain("character", Character.ContentId, 2000);
            var domain = wallet.ToString();
            (string, object?)[] values = [("$fence", maximum),
                ("$domain", domain), ("$asset", LedgerKeys.Asset(new(AssetNamespace.Item, 1))),
                ("$buckets", JsonSerializer.Serialize(buckets))];
            const string scope = "o.commit_id <= $fence";
            const string intervals = "WITH " + CalendarBucketsSql;
            var points = buckets.ToDictionary(b => b[0], b => new MoneyTrendPoint(At(b[0]), At(b[1]),
                TimeZoneInfo.ConvertTime(At(b[0]), timeZone), TimeZoneInfo.ConvertTime(At(b[1]), timeZone),
                new(0, 0, 0, 0), null, 0, 0, 0, 0, 0, 0, 0));
            var sources = ImmutableArray.CreateBuilder<MoneyTrendSource>();
            using (var cmd = SqliteRuntime.Command(db, $"""
                {intervals}, legs AS MATERIALIZED (
                SELECT b.start,{WalletLegColumns}
                FROM {CalendarLegs(db, false, null, domain, maximum, money: true)}
                WHERE {scope} AND f.domain {WithSales} AND f.asset=$asset AND f.currency=1 AND f.verified=1
                    AND {MoneyUnreplacedFlow(db)})
                SELECT start,{WalletAmountColumns},count(*),cause,sum(CASE WHEN f.confidence=2 THEN 1 ELSE 0 END)
                FROM legs f GROUP BY start,cause ORDER BY start,cause
                """, values))
            using (var rows = cmd.ExecuteReader()) while (rows.Read())
            {
                var key = rows.GetInt64(0);
                var current = points[key];
                var amounts = new MoneyTrendAmounts(rows.GetInt64(1),rows.GetInt64(2),rows.GetInt64(3),rows.GetInt64(4));
                var legs = rows.GetInt64(10);
                if (!rows.IsDBNull(11))
                {
                    var cause = (FlowCause)rows.GetInt32(11);
                    if (!Enum.IsDefined(cause)) throw new InvalidDataException("Unsupported money source.");
                    var confirmed = rows.GetInt64(12);
                    sources.Add(new(current.FromUtc, cause, amounts, confirmed, legs - confirmed));
                }
                checked
                {
                    points[key] = current with
                    {
                        Amounts = new(current.Amounts.ConfirmedIncome + amounts.ConfirmedIncome,
                            current.Amounts.ConfirmedExpense + amounts.ConfirmedExpense,
                            current.Amounts.EstimatedIncome + amounts.EstimatedIncome,
                            current.Amounts.EstimatedExpense + amounts.EstimatedExpense),
                        UnresolvedIn = current.UnresolvedIn + rows.GetInt64(5),
                        UnresolvedOut = current.UnresolvedOut + rows.GetInt64(6),
                        MovedIn = current.MovedIn + rows.GetInt64(7), MovedOut = current.MovedOut + rows.GetInt64(8), PaidToRetainers = current.PaidToRetainers + rows.GetInt64(9), FlowLegs = current.FlowLegs + legs
                    };
                }
            }
            using (var cmd = SqliteRuntime.Command(db, WalletQuantitiesSql(db, CalendarBucketsSql, domain, maximum), values))
            using (var rows = cmd.ExecuteReader()) while (rows.Read())
            {
                var key = rows.GetInt64(0);
                points[key] = points[key] with { ObservedNet = rows.IsDBNull(1) ? null : rows.GetInt64(1),
                    ComparedValues = rows.GetInt64(2), BaselineValues = rows.GetInt64(3), UnappliedValues = rows.GetInt64(4),
                    UnprovenQuantityValues = rows.GetInt64(5) };
            }
            using (var cmd = SqliteRuntime.Command(db, $"""
                {intervals}
                SELECT b.start,count(*) FROM {CalendarGaps(db, maximum)}
                WHERE {scope} AND {WalletGap} GROUP BY b.start
                """, values))
            using (var rows = cmd.ExecuteReader()) while (rows.Read())
            { var key = rows.GetInt64(0); points[key] = points[key] with { GapRecords = rows.GetInt64(1) }; }
            return new MoneyTrendSnapshot(actual, rev, maximum, range, wallet, period, timeZone.Id, timeZone.ToSerializedString(),
                start, end, start > range.FromUtc ? start : null, points.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToImmutableArray())
                { Sources = sources.ToImmutable() };
        }, cancellationToken);
    }
}
