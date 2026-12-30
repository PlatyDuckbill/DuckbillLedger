using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

public enum StatisticsPeriod { Day, Week, Month }
public sealed record PeriodAmounts(long Acquired, long Expended, long ConversionIn, long ConversionOut);
public sealed record PeriodFlowRow(DateTimeOffset FromUtc, DateTimeOffset ToUtc, AssetKey Asset, string Name,
    bool IsCurrency, FlowCause Cause, PeriodAmounts Confirmed, PeriodAmounts Estimated, long UnresolvedLegs, long TransferLegs,
    DateTimeOffset FromLocal, DateTimeOffset ToLocal);
public sealed record StatisticsCursor(long FromTicks, bool IsCurrency, string Asset, FlowCause Cause);
public sealed record StatisticsPage(Guid Dataset, Guid Revision, long Fence, StatisticsPeriod Period, string TimeZone,
    DateTimeOffset WindowFromUtc, DateTimeOffset WindowToUtc, ImmutableArray<PeriodFlowRow> Rows,
    StatisticsCursor? Next, DateTimeOffset? OlderWindowToUtc, string CalendarRules,
    DateTimeOffset WindowFromLocal, DateTimeOffset WindowToLocal)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public StatisticsTrail<StatisticsCursor> Trail { get; init; } = StatisticsTrail<StatisticsCursor>.Empty;
}
public sealed record StatisticsExportProgress(long RowsWritten, int PagesRead, DateTimeOffset WindowFromUtc, DateTimeOffset WindowToUtc);
public sealed record FlowTrendPoint(PeriodFlowRow Values, bool HasRecords);
/// <summary>One exact asset, unit and automatic cause. Empty periods are zero recorded financial
/// totals, never evidence that the asset's actual balance or observation coverage was zero.</summary>
public sealed record FlowTrendSnapshot(HistoryFilter Filter, StatisticsPage Source, AssetKey Asset, bool IsCurrency,
    FlowCause Cause, string Name, ImmutableArray<FlowTrendPoint> Points);
