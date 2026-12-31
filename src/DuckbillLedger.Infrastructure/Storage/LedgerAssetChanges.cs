using System.Collections.Immutable;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>How much one asset changed in a period, over every observed place together.
/// A move between two places that was saved as one record is not a change.</summary>
public sealed record AssetChange(AssetKey Asset, string Name, long Gained, long Lost, long Records, DateTimeOffset LastAt)
{
    public long Net => checked(Gained - Lost);
}

public sealed record AssetChangePage(Guid Dataset, Guid Revision, long Fence, HistoryRange Range, ImmutableArray<AssetChange> Rows)
{
    public HistoryFilter History(AssetChange row) => new(Range) { ItemId = row.Asset.Id, ExactAsset = row.Asset };
}

public sealed partial class LedgerReader
{
    /// <summary>Assets that changed in the period, the latest first. Starting quantities, unverified
    /// quantities and quantities that were not applied are not changes.</summary>
    public Task<AssetChangePage> AssetChangesAsync(HistoryRange range, long? fence = null, Guid? dataset = null, Guid? revision = null,
        CancellationToken cancellationToken = default)
    {
        if (!range.IsValid || fence < 0) throw new ArgumentException("Invalid asset change request.");
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Asset change source changed; refresh the query.");
            var maximum = HistoryFence(db, fence); var rows = ImmutableArray.CreateBuilder<AssetChange>();
            using var command = SqliteRuntime.Command(db, """
                WITH changed AS (
                    SELECT q.asset,q.item_id,q.commit_id,o.observed,sum(q.after_qty-q.before_qty) n
                    FROM Observations o JOIN QuantityChanges q ON q.commit_id=o.commit_id
                    WHERE o.observed>=$from AND o.observed<$to AND o.commit_id<=$fence
                        AND q.applied=1 AND q.before_qty IS NOT NULL AND q.before_qty<>q.after_qty
                    GROUP BY q.commit_id,q.asset
                )
                SELECT c.asset,coalesce((SELECT max(h.name) FROM Holdings h WHERE h.asset=c.asset),
                    (SELECT f.name FROM Flows f WHERE f.item_id=c.item_id AND f.asset=c.asset LIMIT 1),''),
                    sum(CASE WHEN n>0 THEN n ELSE 0 END),sum(CASE WHEN n<0 THEN -n ELSE 0 END),count(*),max(c.observed)
                FROM changed c WHERE n<>0 GROUP BY c.asset ORDER BY max(c.observed) DESC,c.asset LIMIT 65536
                """, ("$from", range.FromUtc.UtcTicks), ("$to", range.ToUtc.UtcTicks), ("$fence", maximum));
            using var found = command.ExecuteReader();
            while (found.Read())
                rows.Add(new(LedgerKeys.ParseAsset(found.GetString(0)), found.GetString(1), found.GetInt64(2), found.GetInt64(3), found.GetInt64(4), At(found.GetInt64(5))));
            return new AssetChangePage(actualDataset, actualRevision, maximum, range, rows.ToImmutable());
        }, cancellationToken);
    }
}

public sealed partial class LedgerBrowser
{
    public bool TryLoadAssetChanges(LedgerBrowserState expected)
    {
        lock (gate)
        {
            if (!CanNavigate(expected)) return false;
            Start(WithAssetChangesAsync);
            return true;
        }
    }

    // The rows carry the names that the page shows, so its search finds what the player reads.
    private async Task<LedgerBrowserState> WithAssetChangesAsync(LedgerBrowserState s, CancellationToken token)
    {
        if (s.Dashboard is not { } view) return s;
        var page = await Reader(s).AssetChangesAsync(s.Filter.Range, view.Fence, view.Dataset, view.Revision, token).ConfigureAwait(false);
        if (AssetNames is { } lookup)
        {
            var named = ImmutableArray.CreateBuilder<AssetChange>(page.Rows.Length);
            foreach (var row in page.Rows) named.Add(row with { Name = await lookup(row.Asset, row.Name, s.Purpose == LedgerPurpose.Offline, token).ConfigureAwait(false) });
            page = page with { Rows = named.MoveToImmutable() };
        }
        return s with { AssetChanges = page };
    }

    /// <summary>After an automatic update, everything that the open page showed is read again before it is published.</summary>
    private async Task<LedgerBrowserState> WithShownViewsAsync(LedgerBrowserState next, LedgerBrowserState shown, CancellationToken token)
    {
        if (shown.MoneyTrend is { } chart) next = await WithMoneyTrendAsync(next, chart.Period, token).ConfigureAwait(false);
        if (next.Dashboard is not { } view || shown.AssetChanges is null && shown.MoneyPlaces is null && shown.HistoricalBalances is null) return next;
        var started = timeProvider.GetTimestamp();
        try
        {
            if (shown.AssetChanges is not null) next = await WithAssetChangesAsync(next, token).ConfigureAwait(false);
            if (shown.MoneyPlaces is not null) next = await WithMoneyPlacesAsync(next, token).ConfigureAwait(false);
            if (shown.HistoricalBalances is { NewerWindowEnds.IsEmpty: true } balances)
                next = next with { HistoricalBalances = await Reader(next).HistoricalBalancesAsync(next.Filter.Range, balances.Asset, balances.Domain, balances.Period,
                    timeProvider.LocalTimeZone, fence: view.Fence, dataset: view.Dataset, revision: view.Revision, cancellationToken: token).ConfigureAwait(false) };
            lock (gate) viewReadTime += timeProvider.GetElapsedTime(started);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The totals stay. The page asks for the missing part itself and shows its error.
            try { reportError?.Invoke(exception); } catch { }
        }
        return next;
    }
}
