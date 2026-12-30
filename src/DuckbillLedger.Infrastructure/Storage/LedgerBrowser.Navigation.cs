using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public enum HistoryOrigin { Dashboard, Assets, Locations, FinancialStatistics, QuantityStatistics }

// One level only. Never keep a recursive browser state, old restore preview,
// data operation, expanded evidence or previously loaded history windows here.
public sealed record HistoryReturnPoint(HistoryOrigin Origin, DashboardSnapshot Dashboard,
    HistoryFilter Filter, bool UsesDefaultPeriod, MoneyPeriodPreset? MoneyPeriod,
    MoneyFlowSnapshot? MoneyFlow, MoneyTrendSnapshot? MoneyTrend, StatisticsPage? Statistics,
    QuantityStatisticsPage? QuantityStatistics, FlowTrendSnapshot? FlowTrend)
{
    public MoneyComparison? PeriodComparison { get; init; }
    public AssetChangePage? AssetChanges { get; init; }
    public HistoricalBalancePage? WalletBalances { get; init; }
}

public sealed partial class LedgerBrowser
{
    private bool CanNavigate(LedgerBrowserState expected) =>
        !stopped && !state.Busy && state.Restore is null && state.Path is not null &&
        state.Dashboard is not null && stateDataEpoch == dataEpoch && ReferenceEquals(state, expected);

    /// <summary>Only the displayed row may start a drill-down. A stale click must
    /// never replace a pending export, a restore preview, or a newer selection.</summary>
    public bool TryOpenRelatedHistory(LedgerBrowserState expected, HistoryFilter filter, HistoryOrigin origin)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || filter is null || !DisplayedSelection(expected, filter, origin)) return false;
            Start((s, token) => OpenHistoryAtAsync(s, filter, origin, token));
            return true;
        }
    }

    private static bool DisplayedSelection(LedgerBrowserState s, HistoryFilter filter, HistoryOrigin origin)
    {
        var view = s.Dashboard!;
        if (origin == HistoryOrigin.FinancialStatistics)
            return s.Statistics is { } page && page.Fence == view.Fence && page.Dataset == view.Dataset && page.Revision == view.Revision &&
                (page.Rows.Any(row => s.Filter.ForStatistics(row) == filter) ||
                 s.FlowTrend is { } trend && trend.Filter == s.Filter &&
                 trend.Points.Any(p => p.HasRecords && s.Filter.ForStatistics(p.Values) == filter));
        if (origin == HistoryOrigin.QuantityStatistics)
            return s.QuantityStatistics is { } quantities && quantities.Fence == view.Fence &&
                quantities.Dataset == view.Dataset && quantities.Revision == view.Revision &&
                quantities.Rows.Any(row => s.Filter.ForQuantities(row) == filter);
        if (origin is HistoryOrigin.Assets or HistoryOrigin.Dashboard && filter.ExactAsset is { } asset &&
            (view.Holdings.Any(h => h.Asset == asset && filter == s.Filter.ForAsset(h.Asset, h.IsCurrency)) ||
                origin == HistoryOrigin.Dashboard && view.Totals.Any(t => t.Asset == asset && filter == s.Filter.ForAsset(t.Asset, t.IsCurrency))))
            return true;
        if (origin is HistoryOrigin.Locations or HistoryOrigin.Dashboard && filter.Domain is { } location &&
            filter == s.Filter.ForLocation(location) && (view.Coverage.Any(c => c.Domain.ToString() == location) ||
                s.CaptureScope?.Domains.Any(c => c.Domain.ToString() == location) == true)) return true;
        if (origin != HistoryOrigin.Dashboard || s.MoneyFlow is not { } money ||
            money.Fence != view.Fence || money.Dataset != view.Dataset || money.Revision != view.Revision) return false;
        if (s.PeriodComparison is { } comparison)
            return ReferenceEquals(comparison.Current, money) && comparison.OffersHistory(filter);
        if (s.AssetChanges is { } changes && changes.Fence == view.Fence && changes.Dataset == view.Dataset && changes.Revision == view.Revision &&
            changes.Rows.Any(row => changes.History(row) == filter)) return true;
        if (s.WalletBalances is { } balances && balances.MatchesWallet(money, s.Character) &&
            Enumerable.Range(1, balances.Points.Length - 1).Any(point => balances.WalletHistory(point) == filter)) return true;
        if (filter == money.History() || money.Records().Offers(filter)) return true;
        if (filter == money.History(true)) return money.Income(true) != 0;
        if (filter == money.History(false)) return money.Expense(true) != 0;
        if (filter == money.UnresolvedHistory()) return money.UnresolvedIn != 0 || money.UnresolvedOut != 0;
        var estimates = filter.MoneyScope == MoneyHistoryScope.SourceWithEstimates;
        if (filter.Cause is { } cause && filter == money.History(cause, estimates))
            return money.Sources.Any(row => row.Cause == cause && (row.Income(estimates) != 0 || row.Expense(estimates) != 0));
        if (filter.Group is { } group && filter == money.History(group, estimates))
            return money.Group(group) is { } row && (row.Income(estimates) != 0 || row.Expense(estimates) != 0);
        return s.MoneyTrend is { } chart && chart.Matches(money) && chart.OffersHistory(filter);
    }

    private async Task<LedgerBrowserState> OpenHistoryAtAsync(LedgerBrowserState s, HistoryFilter filter,
        HistoryOrigin origin, CancellationToken token)
    {
        var source = s.Dashboard ?? throw new InvalidOperationException("Open a saved ledger first.");
        var reader = Reader(s);
        var dashboard = await reader.DashboardAtAsync(filter, source.Fence, source.Dataset, source.Revision, token).ConfigureAwait(false);
        var reuse = s.MoneyFlow is { } money && money.Range == filter.Range && money.Fence == dashboard.Fence &&
            money.Dataset == dashboard.Dataset && money.Revision == dashboard.Revision ? money : null;
        if (s.PeriodComparison is { } comparison && ReferenceEquals(s.MoneyFlow, comparison.Current) &&
            filter.Range == comparison.Previous.Range) reuse = comparison.Previous;
        var result = await PrepareViewAsync(s with { Filter = filter, UsesDefaultPeriod = false, MoneyPeriod = null },
            reader, dashboard, token, reuse: reuse).ConfigureAwait(false);
        return result with
        {
            MoneyTrend = result.MoneyFlow is { } prepared && s.MoneyTrend?.Matches(prepared) == true ? s.MoneyTrend : null,
            HistoryReturn = new(origin, source, s.Filter, s.UsesDefaultPeriod, s.MoneyPeriod, s.MoneyFlow, s.MoneyTrend,
                s.Statistics, s.QuantityStatistics, s.FlowTrend)
                { PeriodComparison = origin == HistoryOrigin.Dashboard ? s.PeriodComparison : null, AssetChanges = s.AssetChanges,
                    WalletBalances = origin == HistoryOrigin.Dashboard ? s.WalletBalances : null }
        };
    }

    public bool TryReturnFromHistory(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.HistoryReturn is not { } back || expected.Dashboard is not { } view ||
                view.Dataset != back.Dashboard.Dataset || view.Revision != back.Dashboard.Revision || view.Fence != back.Dashboard.Fence)
                return false;
            Start(async (s, token) =>
            {
                // Re-read both first pages at the old fence to validate the on-disk
                // revision. Current Holdings may already be newer, so restore their
                // original immutable snapshot instead of re-querying mutable rows.
                var result = await PrepareViewAsync(s with { Filter = back.Filter, UsesDefaultPeriod = back.UsesDefaultPeriod,
                    MoneyPeriod = back.MoneyPeriod }, Reader(s), back.Dashboard, token, reuse: back.MoneyFlow).ConfigureAwait(false);
                return result with { Statistics = back.Statistics, QuantityStatistics = back.QuantityStatistics,
                    FlowTrend = back.FlowTrend, MoneyTrend = back.MoneyTrend, PeriodComparison = back.PeriodComparison, AssetChanges = back.AssetChanges,
                    WalletBalances = back.WalletBalances };
            });
            return true;
        }
    }
}
