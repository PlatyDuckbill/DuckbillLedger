using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // The armoire and the dresser are read every two seconds, so an item leaves the bag in one record and is in the store in a later one.
    private static readonly long StorageWindow = TimeSpan.FromSeconds(4).Ticks;
    private const string Stores = "('" + CharacterCabinetProjector.Source + "','" + CharacterDresserProjector.Source + "')";

    /// <summary>Records whose every change is the other half of a change in the armoire or dresser of the same character.
    /// Both halves are own quantities that were read: the same item, one less here and one more there, and only one such pair at that time.
    /// Nothing stored changes, and a record with anything else in it stays as it is.</summary>
    private static Dictionary<long, StorageMove> StorageMoves(SqliteConnection db, IReadOnlyList<HistoryItem> roots, IReadOnlyDictionary<long, (uint Item, long Change)[]> changes, long fence)
    {
        var result = new Dictionary<long, StorageMove>(); if (changes.Count == 0) return result;
        var hint = HasFilterIndex(db, "ix_observed") ? "INDEXED BY ix_observed" : "";
        var picked = roots.Where(root => changes.ContainsKey(root.Commit)).ToArray();
        var from = picked.Min(root => root.ObservedAt.UtcTicks) - StorageWindow * 2; var to = picked.Max(root => root.ObservedAt.UtcTicks) + StorageWindow * 2;
        var stores = new List<StoreChange>(); var bags = new List<StoreChange>();
        void Read(string sql, List<StoreChange> into, params (string, object?)[] values)
        {
            using var cmd = SqliteRuntime.Command(db, sql, values); using var rows = cmd.ExecuteReader();
            while (rows.Read()) into.Add(new(rows.GetInt64(0), rows.GetString(1), rows.GetInt64(2), rows.GetString(3), checked((uint)rows.GetInt64(4)), rows.GetInt64(5)));
        }
        const string Net = "GROUP BY o.commit_id,q.item_id HAVING count(q.before_qty)=count(*) AND min(q.applied)=1 AND sum(q.after_qty-q.before_qty)<>0";
        // Most pages have no such record, and then this one read is all.
        Read($"""
            SELECT o.commit_id,o.session,o.observed,o.source,q.item_id,sum(q.after_qty-q.before_qty) FROM Observations o {hint} CROSS JOIN QuantityChanges q ON q.commit_id=o.commit_id
            WHERE o.observed BETWEEN $from AND $to AND o.source IN{Stores} AND o.has_gap=0 AND o.commit_id<=$fence {Net}
            """, stores, ("$from", from), ("$to", to), ("$fence", fence));
        if (stores.Count == 0) return result;
        Read($"""
            SELECT o.commit_id,o.session,o.observed,o.source,q.item_id,sum(q.after_qty-q.before_qty)
            FROM (SELECT DISTINCT b.commit_id FROM json_each($stores) key CROSS JOIN Observations s ON s.commit_id=key.value
                CROSS JOIN Observations b {hint} ON b.observed BETWEEN s.observed-$window AND s.observed+$window AND b.session=s.session
                WHERE b.source IN('{CharacterInventoryProjector.Source}','{CharacterArmouryProjector.Source}') AND b.has_gap=0 AND b.commit_id<=$fence) near
            CROSS JOIN Observations o ON o.commit_id=near.commit_id CROSS JOIN QuantityChanges q ON q.commit_id=o.commit_id {Net}
            """, bags, ("$stores", JsonSerializer.Serialize(stores.Select(store => store.Commit).Distinct())), ("$window", StorageWindow), ("$fence", fence));
        static bool Near(StoreChange a, StoreChange b) => a.Item == b.Item && a.Session == b.Session && Math.Abs(a.Observed - b.Observed) <= StorageWindow;
        var bagsOf = bags.ToLookup(bag => bag.Item); var storesOf = stores.ToLookup(store => store.Item); var pairs = new Dictionary<(long Commit, uint Item), StorageMove>(); var other = new Dictionary<(long Commit, uint Item), long>();
        foreach (var store in stores)
        {
            if (bagsOf[store.Item].Where(bag => Near(bag, store)).Take(2).ToArray() is not [var bag] || bag.Change != -store.Change || storesOf[store.Item].Count(second => Near(second, bag)) != 1) continue;
            var dresser = store.Source == CharacterDresserProjector.Source; var put = store.Change > 0;
            pairs[(bag.Commit, bag.Item)] = new(dresser, put, false); pairs[(store.Commit, store.Item)] = new(dresser, put, true); other[(store.Commit, store.Item)] = bag.Commit;
        }
        // The row of the store is left out only when the row of the bag tells the whole move.
        var told = bags.GroupBy(bag => bag.Commit).Where(bag => bag.Select(part => pairs.TryGetValue((part.Commit, part.Item), out var move) ? move : (StorageMove?)null).Distinct().ToArray() is [{ }]).Select(bag => bag.Key).ToHashSet();
        foreach (var (commit, items) in changes)
        {
            var found = items.Select(item => pairs.TryGetValue((commit, item.Item), out var move) ? move : (StorageMove?)null).Distinct().ToArray();
            // One armoire record can hold items put in and taken out. Its rows are the records of the bag, so only those need one name.
            if (found.All(move => move is { StoreSide: true })) { if (items.All(item => told.Contains(other[(commit, item.Item)]))) result[commit] = found[0]!.Value; }
            else if (found is [{ } only]) result[commit] = only;
        }
        return result;
    }

    private readonly record struct StoreChange(long Commit, string Session, long Observed, string Source, uint Item, long Change);

    private static Dictionary<long, CapturePlace> SavedPlaces(SqliteConnection db, string roots)
    {
        using var cmd = SqliteRuntime.Command(db, """
            SELECT commit_id,json_extract(payload,'$.Place.Territory'),coalesce(json_extract(payload,'$.Place.Duty'),0),coalesce(json_extract(payload,'$.Place.Entered'),0) FROM Observations
            WHERE commit_id IN(SELECT value FROM json_each($roots)) AND json_type(payload,'$.Place.Territory')='integer'
            """, ("$roots", roots));
        using var rows = cmd.ExecuteReader(); var result = new Dictionary<long, CapturePlace>();
        while (rows.Read())
            if (rows.GetInt64(1) is > 0 and <= ushort.MaxValue and var territory && rows.GetInt64(2) is >= 0 and <= ushort.MaxValue and var duty && new CapturePlace((uint)territory, (uint)duty, rows.GetInt64(3)) is { IsValid: true } place)
                result[rows.GetInt64(0)] = place;
        return result;
    }
}
