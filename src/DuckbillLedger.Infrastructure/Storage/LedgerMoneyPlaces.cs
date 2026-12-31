using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>Income of one duty or one area. No place means that none was saved with the income, or that a retainer received it.</summary>
public sealed record MoneyPlaceRow(CapturePlace? Place, ImmutableArray<MoneySourceRow> Sources)
{
    public long Income => Sources.Aggregate(0L, (sum, row) => checked(sum + row.Income(true)));
    /// <summary>The same sources with each group as one row.</summary>
    public ImmutableArray<MoneySourceRow> GroupedSources() =>
    [
        .. Sources.GroupBy(row => MoneySourceGroups.Of(row.Cause)).SelectMany(rows => rows.Key is not { } group ? rows.ToArray() :
            [new MoneySourceRow(MoneySourceGroups.Causes(group)[0], checked(rows.Sum(row => row.ConfirmedIncome)), 0, checked(rows.Sum(row => row.EstimatedIncome)), 0) { Group = group }])
    ];
}

public sealed record MoneyPlacePage(Guid Dataset, Guid Revision, long Fence, HistoryRange Range, ImmutableArray<MoneyPlaceRow> Rows)
{
    public long Income => Rows.Aggregate(0L, (sum, row) => checked(sum + row.Income));
    public bool Matches(MoneyFlowSnapshot money) => money.Dataset == Dataset && money.Revision == Revision && money.Fence == Fence && money.Range == Range;
}

public sealed partial class LedgerReader
{
    /// <summary>Where the income of the period was received. The legs are those of MoneyFlowAsync, so the sum is its income.
    /// A classification names the quantity record that it explains, and that record holds the place. Nearby records are never used.</summary>
    public Task<MoneyPlacePage> MoneyPlacesAsync(HistoryRange range, long? fence = null, Guid? dataset = null, Guid? revision = null,
        CancellationToken cancellationToken = default)
    {
        if (!range.IsValid || fence < 0) throw new ArgumentException("Invalid money place request.");
        return ReadAsync(db =>
        {
            var actual = LedgerSchema.Validate(db, Character, Purpose); var current = Revision(db);
            if (dataset is not null && dataset != actual || revision is not null && revision != current)
                throw new InvalidOperationException("Money place source changed; refresh the query.");
            var maximum = HistoryFence(db, fence); var domain = new LedgerDomain("character", Character.ContentId, 2000).ToString();
            var found = new Dictionary<(uint Territory, uint Duty), (CapturePlace? Place, Dictionary<FlowCause, (long Confirmed, long Estimated)> Sources)>();
            using var command = SqliteRuntime.Command(db, $"""
                WITH {SummaryBucket}, legs AS MATERIALIZED (
                    SELECT {WalletCauseColumn} AS cause,f.confidence,f.quantity,
                        CASE WHEN f.domain=$domain THEN coalesce(json_extract(o.payload,'$.Flows[0].QuantityObservation'),o.stable_id) END AS origin
                    FROM {CalendarLegs(db, false, null, domain, maximum, money: true)}
                    WHERE o.commit_id<=$fence AND f.domain {WithSales} AND f.asset=$asset AND f.currency=1 AND f.verified=1 AND f.confidence IN(1,2) AND f.kind=0
                ), placed AS (
                    SELECT l.cause,l.confidence,l.quantity,
                        CASE WHEN json_type(p.payload,'$.Place.Territory')='integer' THEN json_extract(p.payload,'$.Place.Territory') ELSE 0 END AS territory,
                        CASE WHEN json_type(p.payload,'$.Place.Duty')='integer' THEN json_extract(p.payload,'$.Place.Duty') ELSE 0 END AS duty
                    FROM legs l LEFT JOIN Observations p ON p.stable_id=l.origin AND p.commit_id<=$fence
                )
                SELECT territory,duty,cause,sum(CASE WHEN confidence=2 THEN quantity ELSE 0 END),sum(CASE WHEN confidence=1 THEN quantity ELSE 0 END)
                FROM placed GROUP BY territory,duty,cause ORDER BY territory,duty,cause
                """, ("$from", range.FromUtc.UtcTicks), ("$to", range.ToUtc.UtcTicks), ("$fence", maximum), ("$domain", domain), ("$asset", LedgerKeys.Asset(new(AssetNamespace.Item, 1))));
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var cause = (FlowCause)rows.GetInt32(2); if (!Enum.IsDefined(cause)) throw new InvalidDataException("Unsupported money source.");
                CapturePlace? place = rows.GetInt64(0) is > 0 and <= ushort.MaxValue and var territory && rows.GetInt64(1) is >= 0 and <= ushort.MaxValue and var duty ? new((uint)territory, (uint)duty) : null;
                // One duty can have several areas. It is one place, as in the history.
                var key = place is not { } known ? default : known.Duty > 0 ? (0u, known.Duty) : (known.Territory, 0u);
                if (!found.TryGetValue(key, out var entry)) found[key] = entry = (place, []);
                var old = entry.Sources.GetValueOrDefault(cause); entry.Sources[cause] = (checked(old.Confirmed + rows.GetInt64(3)), checked(old.Estimated + rows.GetInt64(4)));
            }
            return new MoneyPlacePage(actual, current, maximum, range, [.. found.Values.Select(entry => new MoneyPlaceRow(entry.Place,
                    [.. entry.Sources.Select(source => new MoneySourceRow(source.Key, source.Value.Confirmed, 0, source.Value.Estimated, 0)).OrderByDescending(row => row.Income(true)).ThenBy(row => row.Cause)]))
                .OrderBy(row => row.Place is null).ThenByDescending(row => row.Income).ThenBy(row => row.Place?.Duty).ThenBy(row => row.Place?.Territory)]);
        }, cancellationToken);
    }
}

public sealed partial class LedgerBrowser
{
    public bool TryLoadMoneyPlaces(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected)) return false;
            Start(WithMoneyPlacesAsync);
            return true;
        }
    }

    private async Task<LedgerBrowserState> WithMoneyPlacesAsync(LedgerBrowserState s, CancellationToken token) => s.Dashboard is not { } view ? s
        : s with { MoneyPlaces = await Reader(s).MoneyPlacesAsync(s.Filter.Range, view.Fence, view.Dataset, view.Revision, token).ConfigureAwait(false) };
}
