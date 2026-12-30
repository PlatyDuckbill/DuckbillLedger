using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerBrowser
{
    // All UI calls carry the exact rendered frame. Even two windows of the
    // same asset can have a different fence, calendar or set of sample points.
    public bool TryLoadHistoricalBalances(LedgerBrowserState expected, AssetKey asset, LedgerDomain domain,
        StatisticsPeriod period, bool refresh = false)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || !asset.IsValid || !domain.IsValid || !Enum.IsDefined(period) ||
                domain.Kind == "character" && domain.OwnerId != expected.Character.ContentId) return false;
            LoadHistoricalBalances(asset, domain, period, refresh);
            return true;
        }
    }

    public bool TryLoadWalletBalances(LedgerBrowserState expected, StatisticsPeriod period)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.PeriodComparison is not null || !Enum.IsDefined(period) || expected.Dashboard is not { } view ||
                expected.MoneyFlow is not { } money || money.Fence != view.Fence || money.Dataset != view.Dataset ||
                money.Revision != view.Revision || money.Range != expected.Filter.Range ||
                money.Wallet != new LedgerDomain("character", expected.Character.ContentId, 2000)) return false;
            var calendar = expected.WalletBalances is { } open
                ? TimeZoneInfo.FromSerializedString(open.CalendarRules) : timeProvider.LocalTimeZone;
            Start(async (s, token) => s with
            {
                WalletOriginal = null,
                WalletBalances = await Reader(s).WalletBalancesAsync(money.Range, period, calendar, fence: view.Fence,
                    dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false)
            });
            return true;
        }
    }

    public bool TryCloseWalletBalances(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanUseBalancePage(expected, true)) return false;
            state = state with { WalletBalances = null, WalletOriginal = null };
            return true;
        }
    }

    private static HistoricalBalancePage? BalancePage(LedgerBrowserState s, bool wallet) =>
        wallet ? s.WalletBalances : s.HistoricalBalances;

    private bool CanUseBalancePage(LedgerBrowserState expected, bool wallet) =>
        CanNavigate(expected) && BalancePage(expected, wallet) is { } page && expected.Dashboard is { } dashboard &&
        page.WalletOnly == wallet && page.Dataset == dashboard.Dataset && page.Revision == dashboard.Revision &&
        page.Fence == dashboard.Fence && page.Range == expected.Filter.Range &&
        (!wallet || expected.MoneyFlow is { } money && page.MatchesWallet(money, expected.Character));

    public bool TryNextHistoricalBalances(LedgerBrowserState expected, bool first = false, bool wallet = false, bool newer = false)
    {
        lock (gate)
        {
            if (!CanUseBalancePage(expected, wallet) || BalancePage(expected, wallet) is not { } page ||
                WindowTarget(page.NewerWindowEnds, page.WindowToUtc, page.OlderWindowToUtc, first, newer) is null) return false;
            StartBalanceWindow(first, wallet, newer);
            return true;
        }
    }

    public bool TryExportHistoricalBalances(LedgerBrowserState expected, string destination, bool wallet = false)
    {
        lock (gate)
        {
            if (!CanUseBalancePage(expected, wallet) || string.IsNullOrWhiteSpace(destination)) return false;
            StartBalanceExport(destination, wallet);
            return true;
        }
    }

    public bool TryOpenBalanceOriginal(LedgerBrowserState expected, HistoricalBalancePoint point, bool wallet = false)
    {
        lock (gate)
        {
            if (!CanUseBalancePage(expected, wallet) || point is not { CanInspect: true, Commit: { } commit } ||
                BalancePage(expected, wallet) is not { } page || commit > page.Fence ||
                !page.Points.Any(row => ReferenceEquals(point, row))) return false;
            state = wallet ? state with { WalletOriginal = null } : state with { BalanceOriginal = null };
            Start(async (snapshot, token) =>
            {
                var result = await ReadOriginalAsync(snapshot, commit, token).ConfigureAwait(false);
                return wallet ? snapshot with { WalletOriginal = result } : snapshot with { BalanceOriginal = result };
            });
            return true;
        }
    }

    public bool TryCloseBalanceOriginal(LedgerBrowserState expected, bool wallet = false)
    {
        lock (gate)
        {
            if (!CanUseBalancePage(expected, wallet) || (wallet ? state.WalletOriginal : state.BalanceOriginal) is null) return false;
            state = wallet ? state with { WalletOriginal = null } : state with { BalanceOriginal = null };
            return true;
        }
    }
}
