using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerBrowser
{
    public bool TryLoadMoneyComparison(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.WalletBalances is not null || expected.PeriodComparison is not null ||
                expected.Dashboard is not { } view || expected.MoneyFlow is not { } money ||
                money.Range != expected.Filter.Range || money.Fence != view.Fence || money.Dataset != view.Dataset ||
                money.Revision != view.Revision || money.Wallet != new LedgerDomain("character", expected.Character.ContentId, 2000) ||
                MoneyComparisonPeriods.From(money.Range, expected.MoneyPeriod, timeProvider.LocalTimeZone) is not { } periods)
                return false;
            Start(async (s, token) =>
            {
                var previous = await Reader(s).MoneyFlowAsync(periods.Previous, view.Fence, view.Dataset, view.Revision, token)
                    .ConfigureAwait(false);
                return s with { PeriodComparison = new(money, previous, periods) };
            });
            return true;
        }
    }

    public bool TryCloseMoneyComparison(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected) || expected.PeriodComparison is not { } comparison ||
                !ReferenceEquals(comparison.Current, expected.MoneyFlow)) return false;
            state = state with { PeriodComparison = null };
            return true;
        }
    }
}
