using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    private static readonly AssetKey WalletAsset = new(AssetNamespace.Item, 1);
    private LedgerDomain CharacterWallet => new("character", Character.ContentId, 2000);

    /// <summary>Sample the last saved observation before each boundary of a
    /// selected period. A later noncurrency observation invalidates the sample,
    /// instead of letting an older known amount appear current.</summary>
    public async Task<HistoricalBalancePage> WalletBalancesAsync(HistoryRange range, StatisticsPeriod period,
        TimeZoneInfo timeZone, DateTimeOffset? windowToUtc = null, long? fence = null, Guid? dataset = null,
        Guid? revision = null, CancellationToken cancellationToken = default)
    {
        var page = await HistoricalBalancesAsync(range, WalletAsset, CharacterWallet, period, timeZone,
            windowToUtc, fence, dataset, revision, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var points = page.Points.Select(point =>
            point.Status != HistoricalBalanceStatus.LastKnown || point.IsCurrency == true ? point :
            point with
            {
                Quantity = null,
                Status = point.IsCurrency == false ? HistoricalBalanceStatus.DifferentUnit : HistoricalBalanceStatus.UnprovenUnit
            }).ToImmutableArray();
        return page with { Points = points, WalletOnly = true };
    }

    internal Task<HistoricalBalancePage> ReadBalanceWindowAsync(HistoricalBalancePage page,
        TimeZoneInfo calendar, DateTimeOffset? end, CancellationToken token)
    {
        if (!page.WalletOnly)
            return HistoricalBalancesAsync(page.Range, page.Asset, page.Domain, page.Period, calendar,
                end, page.Fence, page.Dataset, page.Revision, token);
        if (page.Asset != WalletAsset || page.Domain != CharacterWallet)
            throw new ArgumentException("Wallet balance selection does not match the open character.");
        return WalletBalancesAsync(page.Range, page.Period, calendar, end, page.Fence, page.Dataset, page.Revision, token);
    }
}
