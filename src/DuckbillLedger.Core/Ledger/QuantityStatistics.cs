using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

/// <summary>Unit-specific comparisons for a row that cannot be reduced to one number.</summary>
public sealed record QuantityUnitTotals(long? Currency, long? Items, long? Unlabeled);

/// <summary>Observed quantity comparisons only. A null net means either no
/// applied pair or multiple incompatible units. Separate totals distinguish them.</summary>
public sealed record QuantityPeriodRow(DateTimeOffset FromUtc, DateTimeOffset ToUtc, DateTimeOffset FromLocal,
    DateTimeOffset ToLocal, AssetKey Asset, string Name, bool? IsCurrency, long? ObservedNet,
    long ComparedValues, long BaselineValues, long UnappliedValues, long Domains, long GapRecords, long MissingLabels)
{
    public QuantityUnitTotals? SeparateUnits { get; init; }
}
public sealed record QuantityStatisticsCursor(long FromTicks, string Asset);
public sealed record QuantityStatisticsPage(Guid Dataset, Guid Revision, long Fence, StatisticsPeriod Period, string TimeZone,
    string CalendarRules, DateTimeOffset WindowFromUtc, DateTimeOffset WindowToUtc, DateTimeOffset WindowFromLocal,
    DateTimeOffset WindowToLocal, ImmutableArray<QuantityPeriodRow> Rows, QuantityStatisticsCursor? Next,
    DateTimeOffset? OlderWindowToUtc)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public StatisticsTrail<QuantityStatisticsCursor> Trail { get; init; } = StatisticsTrail<QuantityStatisticsCursor>.Empty;
}
