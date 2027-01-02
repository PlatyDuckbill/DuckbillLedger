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

/// <summary>What the retainers got after one point: gil that the character gave them less what it took back, and gil from sales.</summary>
public readonly record struct RetainerGilAfter(long Given, long Sold);
/// <summary>Since: the first saved record that says something about the gil of the retainers. Nothing is known about the time before it.</summary>
public sealed record RetainerGilTrail(ImmutableArray<RetainerGilAfter> After, DateTimeOffset? Since);

public sealed record HistoricalBalancePage(Guid Dataset, Guid Revision, long Fence, AssetKey Asset,
    LedgerDomain Domain, HistoryRange Range, StatisticsPeriod Period, string TimeZone, string CalendarRules,
    DateTimeOffset WindowFromUtc, DateTimeOffset WindowToUtc, ImmutableArray<HistoricalBalancePoint> Points,
    DateTimeOffset? OlderWindowToUtc)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ImmutableStack<DateTimeOffset> NewerWindowEnds { get; init; } = ImmutableStack<DateTimeOffset>.Empty;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WalletOnly { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public RetainerGilTrail? Trail { get; init; }

    /// <summary>The same points with the gil of the retainers. Only the last amount of a retainer is kept, so each earlier one is that amount without everything that the records say came after.
    /// Null: no point of this period can be told.</summary>
    /// <param name="gil">What the retainers had when they were last seen.</param>
    /// <param name="notified">Sales that the game announced and that no list of the retainers has shown yet. They are not in that amount.</param>
    /// <param name="seen">When the first of them was last seen.</param>
    public HistoricalBalancePage? WithRetainers(long gil, long notified, DateTimeOffset seen)
    {
        if (!WalletOnly || Trail is not { } trail || trail.After.Length != Points.Length) return null;
        var since = trail.Since is { } first && first < seen ? first : seen; var known = false;
        var points = Points.Select((point, i) =>
        {
            var theirs = gil - trail.After[i].Given - Math.Max(0, trail.After[i].Sold - notified);
            if (point.Quantity is not { } own || point.AsOfUtc <= since || theirs < 0) return point.Quantity is null ? point : point with { Quantity = null, Status = HistoricalBalanceStatus.Unverified };
            known = true; return point with { Quantity = own + theirs };
        }).ToImmutableArray();
        return known ? this with { Points = points } : null;
    }

    /// <summary>The gil records between one point and the point before it.</summary>
    public HistoryFilter WalletHistory(int point) =>
        MoneyFlowSnapshot.WalletHistory(new(Points[point - 1].AsOfUtc, Points[point].AsOfUtc), Domain);

    public bool MatchesWallet(MoneyFlowSnapshot money, CharacterKey character) =>
        WalletOnly && Dataset == money.Dataset && Revision == money.Revision && Fence == money.Fence &&
        Range == money.Range && Domain == money.Wallet && Domain == new LedgerDomain("character", character.ContentId, 2000) &&
        Asset == new AssetKey(AssetNamespace.Item, 1) && !Points.IsDefaultOrEmpty &&
        Points.All(p => p.Quantity is null || p is { IsCurrency: true, Status: HistoricalBalanceStatus.LastKnown });
}
