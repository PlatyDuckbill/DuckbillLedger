using System.Collections.Immutable;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerBrowser
{
    // The latest window can end partway through a day. Reuse visited boundaries
    // instead of adding a fixed duration across DST, weeks or different months.
    private static (DateTimeOffset? End, ImmutableStack<DateTimeOffset> Newer)? WindowTarget(
        ImmutableStack<DateTimeOffset> trail, DateTimeOffset current, DateTimeOffset? older, bool first, bool newer)
    {
        if (first) return newer ? null : (null, ImmutableStack<DateTimeOffset>.Empty);
        if (newer) return trail.IsEmpty ? null : (trail.Peek(), trail.Pop());
        return older.HasValue ? (older, trail.Push(current)) : null;
    }

    public void NextStatistics(bool first = false) =>
        TryMoveStatistics(State, false, first ? StatisticsMove.First : StatisticsMove.Next);

    public void NextQuantityStatistics(bool first = false) =>
        TryMoveStatistics(State, true, first ? StatisticsMove.First : StatisticsMove.Next);

    private bool CanUseStatistics(LedgerBrowserState expected, bool quantities)
    {
        if (!CanNavigate(expected) || expected.Dashboard is not { } view) return false;
        return quantities
            ? expected.QuantityStatistics is { } q && q.Dataset == view.Dataset && q.Revision == view.Revision && q.Fence == view.Fence
            : expected.Statistics is { } p && p.Dataset == view.Dataset && p.Revision == view.Revision && p.Fence == view.Fence;
    }

    public bool TryExportStatistics(LedgerBrowserState expected, bool quantities, string destination)
    {
        lock (gate)
        {
            if (!CanUseStatistics(expected, quantities) || string.IsNullOrWhiteSpace(destination)) return false;
            if (quantities) ExportQuantityStatistics(destination);
            else ExportStatistics(destination);
            return true;
        }
    }

    public bool TryLoadFlowTrend(LedgerBrowserState expected, PeriodFlowRow selection)
    {
        lock (gate)
        {
            if (!CanUseStatistics(expected, false) || expected.Statistics is not { } page ||
                !page.Rows.Any(row => ReferenceEquals(row, selection))) return false;
            LoadFlowTrend(selection, page);
            return true;
        }
    }

    public bool TryMoveStatistics(LedgerBrowserState expected, bool quantities, StatisticsMove move)
    {
        lock (gate)
        {
            if (!CanUseStatistics(expected, quantities)) return false;
            var latest = expected.Filter.Range.ToUtc;
            if (quantities)
            {
                var page = expected.QuantityStatistics!;
                if (page.Trail.Move(move, latest, page.WindowToUtc, page.OlderWindowToUtc, page.Next) is not { } target)
                    return false;
                Start(async (s, token) =>
                {
                    var result = await Reader(s).QuantityStatisticsAsync(s.Filter, page.Period,
                        TimeZoneInfo.FromSerializedString(page.CalendarRules), cursor: target.Trail.Cursor,
                        windowToUtc: target.End, fence: page.Fence, dataset: page.Dataset, revision: page.Revision,
                        cancellationToken: token).ConfigureAwait(false);
                    return s with { QuantityStatistics = result with { Trail = target.Trail } };
                });
            }
            else
            {
                var page = expected.Statistics!;
                if (page.Trail.Move(move, latest, page.WindowToUtc, page.OlderWindowToUtc, page.Next) is not { } target)
                    return false;
                Start(async (s, token) =>
                {
                    var result = await Reader(s).StatisticsAsync(s.Filter, page.Period,
                        TimeZoneInfo.FromSerializedString(page.CalendarRules), cursor: target.Trail.Cursor,
                        windowToUtc: target.End, fence: page.Fence, dataset: page.Dataset, revision: page.Revision,
                        cancellationToken: token).ConfigureAwait(false);
                    return s with { FlowTrend = null, Statistics = result with { Trail = target.Trail } };
                });
            }
            return true;
        }
    }
}
