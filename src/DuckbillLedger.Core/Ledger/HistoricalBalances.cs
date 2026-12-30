using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

public enum HistoricalBalanceStatus { LastKnown, NeverObserved, Gap, Unverified, MissingOriginal, ClockConflict, DifferentUnit, UnprovenUnit }

/// <summary>A last-observed quantity in ONE exact asset/location, strictly before AsOfUtc.
/// Sampling does not prove continuous observation or income. Unknown quantities remain null.</summary>
public sealed record HistoricalBalancePoint(DateTimeOffset AsOfUtc, DateTimeOffset AsOfLocal,
    long? Quantity, HistoricalBalanceStatus Status, DateTimeOffset? ObservedAt, long? Commit,
    string Name, bool? IsCurrency, bool IsBaseline)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanInspect => Commit is > 0 && Status is not (HistoricalBalanceStatus.ClockConflict or HistoricalBalanceStatus.NeverObserved);
}

public sealed record HistoricalBalancePage(Guid Dataset, Guid Revision, long Fence, AssetKey Asset,
    LedgerDomain Domain, HistoryRange Range, StatisticsPeriod Period, string TimeZone, string CalendarRules,
    DateTimeOffset WindowFromUtc, DateTimeOffset WindowToUtc, ImmutableArray<HistoricalBalancePoint> Points,
    DateTimeOffset? OlderWindowToUtc)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ImmutableStack<DateTimeOffset> NewerWindowEnds { get; init; } = ImmutableStack<DateTimeOffset>.Empty;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WalletOnly { get; init; }

    /// <summary>The gil records between one point and the point before it.</summary>
    public HistoryFilter WalletHistory(int point) =>
        MoneyFlowSnapshot.WalletHistory(new(Points[point - 1].AsOfUtc, Points[point].AsOfUtc), Domain);

    public bool MatchesWallet(MoneyFlowSnapshot money, CharacterKey character) =>
        WalletOnly && Dataset == money.Dataset && Revision == money.Revision && Fence == money.Fence &&
        Range == money.Range && Domain == money.Wallet && Domain == new LedgerDomain("character", character.ContentId, 2000) &&
        Asset == new AssetKey(AssetNamespace.Item, 1) && !Points.IsDefaultOrEmpty &&
        Points.All(p => p.Quantity is null || p is { IsCurrency: true, Status: HistoricalBalanceStatus.LastKnown });
}
