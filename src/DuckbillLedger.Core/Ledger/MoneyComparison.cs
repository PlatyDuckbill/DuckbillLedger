using System.Collections.Immutable;

namespace DuckbillLedger.Core.Ledger;

public enum MoneyComparisonBasis { EqualDuration, PreviousDay, PreviousWeek, MonthToDate, ShorterMonth, FullMonth }
public enum MoneyComparisonMetric { Income, Expense, Net }

/// <summary>Derive both half-open intervals from the applied selection. Never consult the
/// system clock when opening or returning from an older dashboard.</summary>
public sealed record MoneyComparisonPeriods(HistoryRange Current, HistoryRange Previous,
    MoneyComparisonBasis Basis, TimeZoneInfo Calendar)
{
    public static MoneyComparisonPeriods? From(HistoryRange current, MoneyPeriodPreset? preset, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (!current.IsValid || preset is MoneyPeriodPreset.AllTime or MoneyPeriodPreset.ThisSession || preset is { } value && !Enum.IsDefined(value)) return null;
        var first = TimeZoneInfo.ConvertTime(current.FromUtc, zone).Date;
        var cutoff = TimeZoneInfo.ConvertTime(current.ToUtc, zone).DateTime;
        try
        {
            DateTimeOffset from, to;
            MoneyComparisonBasis basis;
            switch (preset)
            {
                case MoneyPeriodPreset.Today:
                case MoneyPeriodPreset.ThisWeek:
                    var days = preset == MoneyPeriodPreset.Today ? 1 : 7;
                    basis = days == 1 ? MoneyComparisonBasis.PreviousDay : MoneyComparisonBasis.PreviousWeek;
                    from = MoneyPeriods.LocalBoundary(first.AddDays(-days), zone);
                    to = MoneyPeriods.LocalBoundary(cutoff.AddDays(-days), zone);
                    break;
                case MoneyPeriodPreset.ThisMonth:
                    var start = new DateTime(first.Year, first.Month, 1);
                    var previous = start.AddMonths(-1);
                    from = MoneyPeriods.LocalBoundary(previous, zone);
                    if (cutoff.Day > DateTime.DaysInMonth(previous.Year, previous.Month))
                    {
                        basis = MoneyComparisonBasis.ShorterMonth;
                        to = current.FromUtc;
                    }
                    else
                    {
                        basis = MoneyComparisonBasis.MonthToDate;
                        to = MoneyPeriods.LocalBoundary(cutoff.AddMonths(-1), zone);
                    }
                    break;
                case MoneyPeriodPreset.PreviousMonth:
                    basis = MoneyComparisonBasis.FullMonth;
                    from = MoneyPeriods.LocalBoundary(new DateTime(first.Year, first.Month, 1).AddMonths(-1), zone);
                    to = current.FromUtc;
                    break;
                default:
                    basis = MoneyComparisonBasis.EqualDuration;
                    to = current.FromUtc;
                    from = to - (current.ToUtc - current.FromUtc);
                    break;
            }
            return from < to && to <= current.FromUtc ? new(current, new(from, to), basis, zone) : null;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}

public sealed record MoneyComparisonAmounts(long? Previous, long? Current, decimal? Change);
public sealed record MoneyComparisonLine(FlowCause Cause, MoneyComparisonAmounts Amounts, bool HasPrevious, bool HasCurrent)
{
    /// <summary>Set when the line is the sum of several stored sources.</summary>
    public MoneySourceGroup? Group { get; init; }
}

/// <summary>Amounts are classified gil at one commit fence. Unmeasured periods
/// and periods with only starting balances do not supply a numeric zero.</summary>
public sealed class MoneyComparison
{
    public MoneyFlowSnapshot Current { get; }
    public MoneyFlowSnapshot Previous { get; }
    public MoneyComparisonPeriods Periods { get; }

    public MoneyComparison(MoneyFlowSnapshot current, MoneyFlowSnapshot previous, MoneyComparisonPeriods periods)
    {
        if (current.Dataset != previous.Dataset || current.Revision != previous.Revision ||
            current.Fence != previous.Fence || current.Wallet != previous.Wallet ||
            current.Range != periods.Current || previous.Range != periods.Previous ||
            !current.Range.IsValid || !previous.Range.IsValid || previous.Range.ToUtc > current.Range.FromUtc)
            throw new ArgumentException("Comparison requires non-overlapping periods in one saved wallet snapshot.");
        Current = current;
        Previous = previous;
        Periods = periods;
    }

    public static bool HasActivity(MoneyFlowSnapshot period) =>
        !period.Sources.IsDefaultOrEmpty || period.ObservedNet.HasValue || period.UnresolvedIn > 0 || period.UnresolvedOut > 0;

    public static bool Incomplete(MoneyFlowSnapshot period) =>
        period.OpenGaps > 0 || period.UnappliedValues > 0 || period.UnprovenQuantityValues > 0;

    public bool CanCalculateChange => HasActivity(Current) && HasActivity(Previous) && !Incomplete(Current) && !Incomplete(Previous);

    private MoneyComparisonAmounts Amounts(long previous, long current) =>
        new(HasActivity(Previous) ? previous : null, HasActivity(Current) ? current : null,
            CanCalculateChange ? (decimal)current - previous : null);

    private static long Value(MoneyComparisonMetric metric, long income, long expense) => metric switch
    {
        MoneyComparisonMetric.Income => income,
        MoneyComparisonMetric.Expense => expense,
        MoneyComparisonMetric.Net => checked(income - expense),
        _ => throw new ArgumentOutOfRangeException(nameof(metric))
    };

    public MoneyComparisonAmounts Total(MoneyComparisonMetric metric, bool estimates) =>
        Amounts(Value(metric, Previous.Income(estimates), Previous.Expense(estimates)),
            Value(metric, Current.Income(estimates), Current.Expense(estimates)));

    /// <summary>Grouped lines add up to the same totals as the stored sources.</summary>
    public ImmutableArray<MoneyComparisonLine> Lines(MoneyComparisonMetric metric, bool estimates, bool grouped = false)
    {
        if (!Enum.IsDefined(metric)) throw new ArgumentOutOfRangeException(nameof(metric));
        long Measure(MoneySourceRow? row) => Value(metric, row?.Income(estimates) ?? 0, row?.Expense(estimates) ?? 0);
        bool Included(MoneySourceRow? row) => row is not null && (metric == MoneyComparisonMetric.Net
            ? row.Income(estimates) > 0 || row.Expense(estimates) > 0 : Measure(row) > 0);

        // A group stands under its first source, which has no line of its own then.
        var prior = (grouped ? Previous.GroupedSources() : Previous.Sources).ToDictionary(s => s.Cause);
        var selected = (grouped ? Current.GroupedSources() : Current.Sources).ToDictionary(s => s.Cause);
        var lines = new List<MoneyComparisonLine>();
        foreach (var cause in prior.Keys.Union(selected.Keys))
        {
            prior.TryGetValue(cause, out var before);
            selected.TryGetValue(cause, out var after);
            var hasPrevious = Included(before);
            var hasCurrent = Included(after);
            if (!hasPrevious && !hasCurrent) continue;
            lines.Add(new(cause, Amounts(Measure(before), Measure(after)), hasPrevious, hasCurrent) { Group = (after ?? before)!.Group });
        }
        return [..lines.OrderByDescending(row => Math.Abs(row.Amounts.Change ??
                (decimal)(row.Amounts.Current ?? row.Amounts.Previous ?? 0))).ThenBy(row => row.Cause)];
    }

    public bool OffersHistory(HistoryFilter filter)
    {
        var side = filter.Range == Current.Range ? Current : filter.Range == Previous.Range ? Previous : null;
        if (side is null) return false;
        if (side.Records().Offers(filter)) return true;
        if (filter == side.History()) return HasActivity(side) || Incomplete(side) || side.BaselineValues > 0;
        if (filter == side.UnresolvedHistory()) return side.UnresolvedIn > 0 || side.UnresolvedOut > 0;
        if (filter == side.History(true)) return side.Income(true) > 0;
        if (filter == side.History(false)) return side.Expense(true) > 0;
        var estimates = filter.MoneyScope == MoneyHistoryScope.SourceWithEstimates;
        if (filter.Group is { } group)
            return filter == side.History(group, estimates) && side.Group(group) is { } sum && (sum.Income(estimates) > 0 || sum.Expense(estimates) > 0);
        return filter.Cause is { } cause && filter == side.History(cause, estimates) &&
            side.Sources.Any(row => row.Cause == cause && (row.Income(estimates) > 0 || row.Expense(estimates) > 0));
    }
}
