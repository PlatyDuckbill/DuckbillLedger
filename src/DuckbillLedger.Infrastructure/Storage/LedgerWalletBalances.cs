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
        var trail = await RetainerTrailAsync(page, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var points = page.Points.Select(point =>
            point.Status != HistoricalBalanceStatus.LastKnown || point.IsCurrency == true ? point :
            point with
            {
                Quantity = null,
                Status = point.IsCurrency == false ? HistoricalBalanceStatus.DifferentUnit : HistoricalBalanceStatus.UnprovenUnit
            }).ToImmutableArray();
        return page with { Points = points, WalletOnly = true, Trail = trail };
    }

    // Deposits, withdrawals and sales after each point, from the same frozen commit as the points.
    private Task<RetainerGilTrail> RetainerTrailAsync(HistoricalBalancePage page, CancellationToken token) => ReadAsync(db =>
    {
        if (LedgerSchema.Validate(db, Character, Purpose) != page.Dataset || Revision(db) != page.Revision)
            throw new InvalidOperationException("Historical balance source changed; refresh the query.");
        var given = new long[page.Points.Length]; var sold = new long[page.Points.Length]; long? first = null;
        using var cmd = SqliteRuntime.Command(db, $"""
            SELECT o.observed,f.domain<>$domain,f.outflow,f.quantity FROM Flows f JOIN Observations o ON o.commit_id=f.commit_id
            WHERE f.domain {WithSales} AND f.commit_id<=$fence AND f.asset=$asset AND f.currency=1 AND f.verified=1 AND f.confidence IN(1,2)
                AND CASE WHEN f.domain<>$domain THEN f.kind=0 ELSE f.kind=2 AND json_extract(o.payload,'$.Flows['||f.ordinal||'].Cause')=$cause END
            """, ("$domain", CharacterWallet.ToString()), ("$fence", page.Fence), ("$asset", LedgerKeys.Asset(WalletAsset)), ("$cause", (int)FlowCause.RetainerTransfer));
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var at = rows.GetInt64(0); var sale = rows.GetInt64(1) != 0; var amount = rows.GetInt64(3); if (first is null || at < first) first = at;
            // The same rule as for the points: a record at the time of a point belongs to what came after it.
            for (var i = 0; i < page.Points.Length && page.Points[i].AsOfUtc.UtcTicks <= at; i++)
                if (sale) sold[i] = checked(sold[i] + amount); else given[i] = checked(given[i] + (rows.GetInt64(2) != 0 ? amount : -amount));
        }
        return new RetainerGilTrail([.. given.Select((amount, i) => new RetainerGilAfter(amount, sold[i]))], first is { } since ? At(since) : null);
    }, token);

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
