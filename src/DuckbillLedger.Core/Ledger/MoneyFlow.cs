using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

public enum MoneyHistoryScope
{
    WalletEvidence, SourceWithEstimates, ConfirmedSource,
    WalletUnapplied, WalletUnknownUnit, WalletBaselines, WalletCompared,
    /// <summary>Every known source together, in one direction.</summary>
    Income, Expense
}

/// <summary>Only observations represented by the displayed wallet counts are
/// eligible. A missing unit remains inspectable without attributing it to gil.</summary>
public readonly record struct WalletRecordLinks(HistoryRange Range, LedgerDomain Wallet,
    long GapRecords, long UnappliedValues, long UnprovenQuantityValues, long BaselineValues, bool HasComparison)
{
    public bool Any => GapRecords > 0 || UnappliedValues > 0 || UnprovenQuantityValues > 0 ||
        BaselineValues > 0 || HasComparison;
    private HistoryFilter Records(MoneyHistoryScope scope) =>
        MoneyFlowSnapshot.WalletHistory(Range, Wallet) with { MoneyScope = scope };

    public HistoryFilter? Gaps => GapRecords > 0 ?
        Records(MoneyHistoryScope.WalletEvidence) with { GapsOnly = true } : null;
    public HistoryFilter? Unapplied => UnappliedValues > 0 ? Records(MoneyHistoryScope.WalletUnapplied) : null;
    public HistoryFilter? UnknownUnits => UnprovenQuantityValues > 0 ? Records(MoneyHistoryScope.WalletUnknownUnit) : null;
    public HistoryFilter? Baselines => BaselineValues > 0 ? Records(MoneyHistoryScope.WalletBaselines) : null;
    public HistoryFilter? Compared => HasComparison ? Records(MoneyHistoryScope.WalletCompared) : null;

    public bool Offers(HistoryFilter filter) => filter is not null && filter.Range == Range &&
        filter == (filter.MoneyScope switch
        {
            MoneyHistoryScope.WalletEvidence when filter.GapsOnly => Gaps,
            MoneyHistoryScope.WalletUnapplied => Unapplied,
            MoneyHistoryScope.WalletUnknownUnit => UnknownUnits,
            MoneyHistoryScope.WalletBaselines => Baselines,
            MoneyHistoryScope.WalletCompared => Compared,
            _ => null
        });
}


public sealed record MoneySourceRow(FlowCause Cause, long ConfirmedIncome, long ConfirmedExpense,
    long EstimatedIncome, long EstimatedExpense)
{
    /// <summary>Set when the row is the sum of several stored sources.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public MoneySourceGroup? Group { get; init; }
    public long Income(bool estimates) => checked(ConfirmedIncome + (estimates ? EstimatedIncome : 0));
    public long Expense(bool estimates) => checked(ConfirmedExpense + (estimates ? EstimatedExpense : 0));
}

/// <summary>One character's body wallet, one fixed read fence. Range affects flows/quantity
/// changes, not the last saved balance. Baselines, gaps and unclassified changes are explicit.</summary>
public sealed record MoneyFlowSnapshot(Guid Dataset, Guid Revision, long Fence, HistoryRange Range,
    LedgerDomain Wallet, long? LastBalance, DomainCoverage? BalanceCoverage, DateTimeOffset? BalanceAt,
    ImmutableArray<MoneySourceRow> Sources, long? ObservedNet, long UnresolvedIn, long UnresolvedOut,
    long BaselineValues, long UnappliedValues, long GapRecords, long UnprovenQuantityValues = 0)
{
    /// <summary>Gil between the character and its own retainers. Neither income, expense nor unknown.</summary>
    public long MovedIn { get; init; }
    public long MovedOut { get; init; }
    /// <summary>Part of the estimated income that was paid to the retainers. It is not in the change of the wallet.</summary>
    public long PaidToRetainers { get; init; }
    /// <summary>Gaps after which the first gil that was read equals the last gil before it, for example an ordinary logout.
    /// No amount is missing there. The gap itself stays in the records.</summary>
    public long SettledGaps { get; init; }
    public long OpenGaps => Math.Max(0, GapRecords - SettledGaps);
    public long Income(bool estimates) => Sources.Aggregate(0L, (sum, row) => checked(sum + row.Income(estimates)));
    public long Expense(bool estimates) => Sources.Aggregate(0L, (sum, row) => checked(sum + row.Expense(estimates)));
    public long ClassifiedNet(bool estimates) => checked(Income(estimates) - Expense(estimates));
    public long? UnexplainedNet(bool estimates) => checked(ObservedNet - ClassifiedNet(estimates) + (estimates ? PaidToRetainers : 0) - (MovedIn - MovedOut));
    public decimal IncomeShare(MoneySourceRow row, bool estimates) => Income(estimates) is var total && total > 0 ? (decimal)row.Income(estimates) / total : 0;
    public decimal ExpenseShare(MoneySourceRow row, bool estimates) => Expense(estimates) is var total && total > 0 ? (decimal)row.Expense(estimates) / total : 0;
    /// <summary>The same sources with each group as one row. Totals do not change.</summary>
    public ImmutableArray<MoneySourceRow> GroupedSources() =>
    [
        .. Sources.Where(row => MoneySourceGroups.Of(row.Cause) is null),
        .. MoneySourceGroups.All.Select(Group).OfType<MoneySourceRow>(),
    ];
    public MoneySourceRow? Group(MoneySourceGroup group)
    {
        var rows = Sources.Where(row => MoneySourceGroups.Of(row.Cause) == group).ToArray();
        return rows.Length == 0 ? null : new(MoneySourceGroups.Causes(group)[0], checked(rows.Sum(row => row.ConfirmedIncome)), checked(rows.Sum(row => row.ConfirmedExpense)),
            checked(rows.Sum(row => row.EstimatedIncome)), checked(rows.Sum(row => row.EstimatedExpense))) { Group = group };
    }
    public HistoryFilter History(MoneySourceGroup group, bool includeEstimates = true) =>
        History(MoneySourceGroups.Causes(group)[0], includeEstimates) with { Group = group };
    public HistoryFilter History(FlowCause? cause = null, bool includeEstimates = true) =>
        WalletHistory(Range, Wallet) with
        {
            Cause = cause,
            MoneyScope = cause is null ? MoneyHistoryScope.WalletEvidence :
                includeEstimates ? MoneyHistoryScope.SourceWithEstimates : MoneyHistoryScope.ConfirmedSource
        };
    /// <summary>Everything that Income(true) or Expense(true) adds up.</summary>
    public HistoryFilter History(bool income) => WalletHistory(Range, Wallet) with { MoneyScope = income ? MoneyHistoryScope.Income : MoneyHistoryScope.Expense };
    public WalletRecordLinks Records() => new(Range, Wallet, GapRecords, UnappliedValues,
        UnprovenQuantityValues, BaselineValues, ObservedNet.HasValue);
    public HistoryFilter UnresolvedHistory() => WalletHistory(Range, Wallet) with { UnresolvedMoneyOnly = true };
    internal static HistoryFilter WalletHistory(HistoryRange range, LedgerDomain wallet) =>
        new(range, 1, wallet.ToString()) { ExactAsset = new(AssetNamespace.Item, 1) };
}

public sealed record MoneyTrendAmounts(long ConfirmedIncome, long ConfirmedExpense, long EstimatedIncome, long EstimatedExpense)
{
    public long Income(bool estimates) => checked(ConfirmedIncome + (estimates ? EstimatedIncome : 0));
    public long Expense(bool estimates) => checked(ConfirmedExpense + (estimates ? EstimatedExpense : 0));
    public long Net(bool estimates) => checked(Income(estimates) - Expense(estimates));
}

/// <summary>Zero means no recorded classified amount, not an observed zero balance.
/// Quantity net stays null without applied before/after comparisons.</summary>
public sealed record MoneyTrendPoint(DateTimeOffset FromUtc, DateTimeOffset ToUtc,
    DateTimeOffset FromLocal, DateTimeOffset ToLocal, MoneyTrendAmounts Amounts,
    long? ObservedNet, long ComparedValues, long UnresolvedIn, long UnresolvedOut,
    long BaselineValues, long UnappliedValues, long GapRecords, long FlowLegs, long UnprovenQuantityValues = 0)
{
    /// <summary>Gil between the character and its own retainers.</summary>
    public long MovedIn { get; init; }
    public long MovedOut { get; init; }
    public long PaidToRetainers { get; init; }
    public bool HasUnresolvedGil() => UnresolvedIn > 0 || UnresolvedOut > 0;
    public bool HasEvidence => ComparedValues > 0 || BaselineValues > 0 || UnappliedValues > 0 || GapRecords > 0 || FlowLegs > 0 || UnprovenQuantityValues > 0;
    public long? Difference(bool estimates) => checked(ObservedNet - Amounts.Net(estimates) + (estimates ? PaidToRetainers : 0) - (MovedIn - MovedOut));
}

/// <summary>Verified, classified wallet legs belonging to one source in one calendar interval.</summary>
public sealed record MoneyTrendSource(DateTimeOffset FromUtc, FlowCause Cause, MoneyTrendAmounts Amounts,
    long ConfirmedLegs, long EstimatedLegs)
{
    public long LegCount(bool estimates) => checked(ConfirmedLegs + (estimates ? EstimatedLegs : 0));
}

public sealed record MoneyTrendSnapshot(Guid Dataset, Guid Revision, long Fence, HistoryRange Range,
    LedgerDomain Wallet, StatisticsPeriod Period, string TimeZone, string CalendarRules,
    DateTimeOffset WindowFromUtc, DateTimeOffset WindowToUtc, DateTimeOffset? OlderWindowToUtc,
    ImmutableArray<MoneyTrendPoint> Points)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public ImmutableStack<DateTimeOffset> NewerWindowEnds { get; init; } = ImmutableStack<DateTimeOffset>.Empty;

    public ImmutableArray<MoneyTrendSource> Sources { get; init; } = [];
    public FlowCause? SelectedSource { get; private init; }
    public bool IncludesEstimates { get; private init; } = true;

    public bool Matches(MoneyFlowSnapshot money) => money.Dataset == Dataset && money.Revision == Revision &&
        money.Fence == Fence && money.Range == Range && money.Wallet == Wallet;
    public WalletRecordLinks Records(MoneyTrendPoint point) => SelectedSource is not null ? default :
        new(new(point.FromUtc, point.ToUtc), Wallet, point.GapRecords, point.UnappliedValues,
            point.UnprovenQuantityValues, point.BaselineValues, point.ComparedValues > 0);
    public HistoryFilter History(MoneyTrendPoint point) => IntervalHistory(point, SelectedSource, IncludesEstimates);

    /// <summary>One interval of a source or of a group.</summary>
    public HistoryFilter History(MoneyTrendPoint point, FlowCause cause) => IntervalHistory(point, cause, true);
    public HistoryFilter History(MoneyTrendPoint point, MoneySourceGroup group) =>
        IntervalHistory(point, MoneySourceGroups.Causes(group)[0], true) with { Group = group };

    /// <summary>The same intervals with only these sources. Nothing about the whole wallet is left in them.</summary>
    public ImmutableArray<MoneyTrendPoint> PointsOf(ImmutableArray<FlowCause> causes)
    {
        var rows = Sources.Where(row => causes.Contains(row.Cause)).ToLookup(row => row.FromUtc);
        return [.. Points.Select(point =>
        {
            var own = rows[point.FromUtc].ToArray();
            return new MoneyTrendPoint(point.FromUtc, point.ToUtc, point.FromLocal, point.ToLocal,
                checked(new(own.Sum(row => row.Amounts.ConfirmedIncome), own.Sum(row => row.Amounts.ConfirmedExpense),
                    own.Sum(row => row.Amounts.EstimatedIncome), own.Sum(row => row.Amounts.EstimatedExpense))),
                null, 0, 0, 0, 0, 0, 0, own.Sum(row => row.LegCount(true)));
        })];
    }

    // An unclassified movement belongs to the wallet, never to a selected
    // source. Absence of such a movement must not open the broader timeline.
    public HistoryFilter? UnresolvedHistory(MoneyTrendPoint point) =>
        SelectedSource is null && point.HasUnresolvedGil()
            ? MoneyFlowSnapshot.WalletHistory(new(point.FromUtc, point.ToUtc), Wallet) with { UnresolvedMoneyOnly = true }
            : null;

    private HistoryFilter IntervalHistory(MoneyTrendPoint point, FlowCause? cause, bool estimates) =>
        MoneyFlowSnapshot.WalletHistory(new(point.FromUtc, point.ToUtc), Wallet) with
        {
            Cause = cause, MoneyScope = cause is null ? MoneyHistoryScope.WalletEvidence :
                estimates ? MoneyHistoryScope.SourceWithEstimates : MoneyHistoryScope.ConfirmedSource
        };

    public bool OffersHistory(HistoryFilter filter)
    {
        var interval = Points.FirstOrDefault(p => p.FromUtc == filter.Range.FromUtc && p.ToUtc == filter.Range.ToUtc);
        if (interval is null || !interval.HasEvidence) return false;
        if (filter.UnresolvedMoneyOnly) return filter == UnresolvedHistory(interval);
        if (filter.Cause is not { } cause) return SelectedSource is null && (filter == History(interval) || Records(interval).Offers(filter));
        var estimates = filter.MoneyScope == MoneyHistoryScope.SourceWithEstimates;
        if (filter.Group is { } group)
            return SelectedSource is null && filter == History(interval, group) &&
                Sources.Any(row => row.FromUtc == interval.FromUtc && MoneySourceGroups.Of(row.Cause) == group && row.LegCount(true) > 0);
        return (SelectedSource is null || SelectedSource == cause && IncludesEstimates == estimates) &&
            filter == IntervalHistory(interval, cause, estimates) &&
            Sources.Any(row => row.FromUtc == interval.FromUtc && row.Cause == cause && row.LegCount(estimates) > 0);
    }

    /// <summary>Filter without re-reading the ledger. Unattributed balance changes,
    /// unresolved legs and gaps belong to the wallet as a whole.</summary>
    public MoneyTrendSnapshot ForSource(FlowCause source, bool estimates)
    {
        if (!Enum.IsDefined(source)) throw new ArgumentOutOfRangeException(nameof(source));
        var rows = Sources.Where(row => row.Cause == source).ToDictionary(row => row.FromUtc);
        var points = ImmutableArray.CreateBuilder<MoneyTrendPoint>(Points.Length);
        foreach (var point in Points)
        {
            rows.TryGetValue(point.FromUtc, out var row);
            var amounts = row?.Amounts ?? new(0, 0, 0, 0);
            if (!estimates) amounts = amounts with { EstimatedIncome = 0, EstimatedExpense = 0 };
            points.Add(new(point.FromUtc, point.ToUtc, point.FromLocal, point.ToLocal, amounts, null, 0,
                0, 0, 0, 0, 0, row?.LegCount(estimates) ?? 0));
        }
        return this with { SelectedSource = source, IncludesEstimates = estimates, Points = points.MoveToImmutable() };
    }
}
