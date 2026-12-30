using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    /// <summary>Every asset that ever changed, with its last saved name. A starting quantity is not a change.</summary>
    public Task<ImmutableArray<(AssetKey Asset, string Name)>> ChangedAssetsAsync(CancellationToken cancellationToken = default) => ReadAsync(db =>
    {
        LedgerSchema.Validate(db, Character, Purpose);
        var found = ImmutableArray.CreateBuilder<(AssetKey, string)>();
        using var command = SqliteRuntime.Command(db, """
            SELECT c.asset,coalesce((SELECT max(h.name) FROM Holdings h WHERE h.asset=c.asset),
                (SELECT f.name FROM Flows f WHERE f.item_id=c.item_id AND f.asset=c.asset LIMIT 1),'')
            FROM (SELECT asset,item_id FROM QuantityChanges WHERE before_qty IS NOT NULL AND before_qty<>after_qty
                UNION SELECT asset,item_id FROM Flows) c ORDER BY c.asset LIMIT 65536
            """);
        using var rows = command.ExecuteReader();
        while (rows.Read()) found.Add((LedgerKeys.ParseAsset(rows.GetString(0)), rows.GetString(1)));
        return found.ToImmutable();
    }, cancellationToken);

    // Only records in which the named asset itself changed. A starting list of the whole bag contains every name.
    private static void ApplyNames(HistoryFilter filter, ref string where, List<(string, object?)> parameters)
    {
        if (filter.Named is not { } names) return;
        parameters.Add(("$namedAssets", JsonSerializer.Serialize(names.Keys)));
        parameters.Add(("$namedItems", JsonSerializer.Serialize(names.Keys.Select(key => LedgerKeys.ParseAsset(key).Id).Distinct())));
        const string Match = "item_id IN(SELECT value FROM json_each($namedItems)) AND asset IN(SELECT value FROM json_each($namedAssets)) AND commit_id<=$fence";
        where += $" AND o.commit_id IN(SELECT commit_id FROM QuantityChanges WHERE {Match} AND before_qty IS NOT NULL AND before_qty<>after_qty UNION SELECT commit_id FROM Flows WHERE {Match})";
    }
}

public sealed partial class LedgerBrowser
{
    /// <summary>Gives the shown name of a saved asset. Without it, saved names are searched.</summary>
    public Func<AssetKey, string, bool, CancellationToken, ValueTask<string>>? AssetNames { get; set; }

    // Again on every load, because a new kind of item can be saved while the search is shown.
    private async Task<HistoryFilter> WithNamedAssetsAsync(LedgerBrowserState s, LedgerReader reader, CancellationToken token)
    {
        if (s.Filter.Named is not { } search) return s.Filter;
        var found = new List<string>();
        foreach (var (asset, saved) in await reader.ChangedAssetsAsync(token).ConfigureAwait(false))
        {
            var name = AssetNames is { } lookup ? await lookup(asset, saved, s.Purpose == LedgerPurpose.Offline, token).ConfigureAwait(false) : saved;
            if (name.Contains(search.Text, StringComparison.OrdinalIgnoreCase)) found.Add(LedgerKeys.Asset(asset));
            if (found.Count == AssetNameFilter.MaximumAssets) break;
        }
        return s.Filter with { Named = search with { Assets = string.Join('\n', found), Count = found.Count } };
    }

    /// <summary>Shows other records of the same period, or of a period that the filter names itself.
    /// The page that opened the earlier records is no longer waiting behind them.</summary>
    public bool TryShowHistory(LedgerBrowserState expected, HistoryFilter filter)
    {
        lock (gate)
        {
            if (!CanNavigate(expected)) return false;
            Start((s, token) =>
            {
                var usesDefault = s.UsesDefaultPeriod; var period = s.MoneyPeriod;
                if (s.HistoryReturn is { } back && back.Filter.Range == filter.Range) (usesDefault, period) = (back.UsesDefaultPeriod, back.MoneyPeriod);
                else if (s.Filter.Range != filter.Range) (usesDefault, period) = (false, null);
                return LoadAsync(s with { Filter = filter, HistoryReturn = null, UsesDefaultPeriod = usesDefault, MoneyPeriod = period }, token);
            });
            return true;
        }
    }
}
