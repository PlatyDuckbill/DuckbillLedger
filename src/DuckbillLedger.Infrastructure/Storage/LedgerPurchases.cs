using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // The game often puts a bought item into the bag a moment after it takes the gil, so they are two records.
    // Nothing stored changes here: the saved notification of an accepted purchase names the item and its number.
    private static ActivityAmount? BoughtItem(SqliteConnection db, IEnumerable<long> members)
    {
        using var cmd = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE commit_id IN(SELECT value FROM json_each($m)) AND source=$source",
            ("$m", JsonSerializer.Serialize(members)), ("$source", CauseLogContracts.LogSource));
        using var rows = cmd.ExecuteReader(); CauseLog? found = null;
        while (rows.Read()) { if (found is not null) return null; found = Purchase(rows.GetString(0)); if (found is null) return null; }
        return found is null ? null : new(found.Asset, "Item " + found.Asset.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), CauseLogContracts.IsCurrency(found.Asset), found.Quantity, null, true, FromQuantity: false);
    }

    /// <summary>Records in which only such an item arrived. The same item and number, within a second, and one of each; otherwise the record stays as it is.</summary>
    private static HashSet<long> BoughtArrivals(SqliteConnection db, IReadOnlyDictionary<long, ActivityAmount> candidates, long fence)
    {
        var result = new HashSet<long>(); if (candidates.Count == 0) return result;
        var hint = HasFilterIndex(db, "ix_observed") ? "INDEXED BY ix_observed" : "";
        var matches = new List<(long Record, long Log, CauseLog Purchase, string Session, long Observed)>();
        using (var cmd = SqliteRuntime.Command(db, $"""
            SELECT r.commit_id,l.commit_id,l.payload,l.session,l.observed FROM Observations r
            CROSS JOIN Observations l {hint} ON l.observed BETWEEN r.observed-$second AND r.observed+$second AND l.session=r.session
            WHERE r.commit_id IN(SELECT value FROM json_each($records)) AND l.source=$source AND l.commit_id<=$fence
                AND json_extract(json_extract(l.payload,'$.Evidence'),'$.LogId') IN(734,735)
                AND EXISTS(SELECT 1 FROM Observations d JOIN Flows f ON f.commit_id=d.commit_id
                    WHERE d.source='character-causes/v1' AND json_extract(d.payload,'$.Flows[0].CauseObservation')=+l.stable_id
                    AND d.commit_id<=$fence AND d.has_gap=0 AND d.flow_count=1 AND f.verified=1 AND f.item_id=1)
            """, ("$records", JsonSerializer.Serialize(candidates.Keys)), ("$second", TimeSpan.TicksPerSecond), ("$source", CauseLogContracts.LogSource), ("$fence", fence)))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
                if (Purchase(rows.GetString(2)) is { } purchase && candidates[rows.GetInt64(0)] is var item && item.Asset == purchase.Asset && item.Change == purchase.Quantity)
                    matches.Add((rows.GetInt64(0), rows.GetInt64(1), purchase, rows.GetString(3), rows.GetInt64(4)));
        foreach (var match in matches)
        {
            if (matches.Count(other => other.Record == match.Record) != 1) continue;
            // The second record may be on another page, so it is looked for in the whole ledger.
            var arrivals = SqliteRuntime.Long(db, $"""
                SELECT count(*) FROM (SELECT o.commit_id FROM Observations o {hint} JOIN QuantityChanges q ON q.commit_id=o.commit_id
                    WHERE o.observed BETWEEN $at-$second AND $at+$second AND o.session=$session AND o.commit_id<=$fence AND q.asset=$asset
                    GROUP BY o.commit_id HAVING sum(q.after_qty-q.before_qty)>0)
                """, ("$at", match.Observed), ("$second", TimeSpan.TicksPerSecond), ("$session", match.Session), ("$fence", fence), ("$asset", LedgerKeys.Asset(match.Purchase.Asset)));
            if (arrivals == 1) result.Add(match.Record);
        }
        return result;
    }

    /// <summary>The exchanges at shops and the opened items of which these records are a part. The evidence names every record of its event, so nothing is searched by time alone.
    /// A record that also holds something else is never put into another row.</summary>
    private static Dictionary<long, (ImmutableArray<ActivityAmount> Others, bool Elsewhere, FlowCause Cause)> SidedEvents(SqliteConnection db, IEnumerable<long> records, long fence)
    {
        var result = new Dictionary<long, (ImmutableArray<ActivityAmount>, bool, FlowCause)>(); var found = new List<(long Record, string Name, ISidedEvidence Trade)>();
        var hint = HasFilterIndex(db, "ix_observed") ? "INDEXED BY ix_observed" : "";
        using (var cmd = SqliteRuntime.Command(db, $"""
            SELECT r.commit_id,r.stable_id,l.payload FROM Observations r
            CROSS JOIN Observations l {hint} ON l.observed BETWEEN r.observed-$long AND r.observed+$second AND l.session=r.session
            WHERE r.commit_id IN(SELECT value FROM json_each($records)) AND l.source=$source AND l.commit_id<=$fence
                AND (json_extract(l.payload,'$.ContractVersion')=$shop AND l.observed>=r.observed-$second OR json_extract(l.payload,'$.ContractVersion')=$opened) AND instr(json_extract(l.payload,'$.Evidence'),r.stable_id)>0
                AND EXISTS(SELECT 1 FROM Observations d JOIN Flows f ON f.commit_id=d.commit_id
                    WHERE d.source='character-causes/v1' AND json_extract(d.payload,'$.Flows[0].CauseObservation')=+l.stable_id
                    AND d.commit_id<=$fence AND d.has_gap=0 AND f.verified=1)
            ORDER BY r.commit_id,l.commit_id
            """, ("$records", JsonSerializer.Serialize(records)), ("$second", TimeSpan.TicksPerSecond), ("$long", (ItemOpenedTracker.LongestAppraisal + 1) * TimeSpan.TicksPerSecond), ("$source", CauseLogContracts.LogSource), ("$shop", ShopTrade.Contract), ("$opened", ItemOpened.Contract), ("$fence", fence)))
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
                if (Sided(rows.GetString(2)) is { } trade && trade.Sides.Any(side => side.Record == rows.GetString(1))) found.Add((rows.GetInt64(0), rows.GetString(1), trade));
        var whole = new Dictionary<(string, string), bool>();
        // Only the evidence of what was paid first speaks for the row, and it must be the only exchange of that record.
        foreach (var record in found.GroupBy(row => (row.Record, row.Name)))
        {
            var exchanges = record.Select(row => row.Trade).DistinctBy(trade => trade.Lead + "|" + string.Join('|', trade.Sides)).ToArray();
            if (exchanges is not [var trade]) continue;
            var others = trade.Sides.Where(side => side.Record != trade.Lead).GroupBy(side => side.Record).Where(sides => Whole(trade, sides.Key)).SelectMany(sides => sides).ToArray();
            if (record.Key.Name != trade.Lead) { if (others.Any(side => side.Record == record.Key.Name)) result.Add(record.Key.Record, ([], true, trade.Cause)); }
            else if (others.Length > 0) result.Add(record.Key.Record, ([.. others.Select(side => new ActivityAmount(side.Asset, "Item " + side.Asset.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ItemNotice.IsWallet(side.Asset) || CauseLogContracts.IsCurrency(side.Asset), side.Change, null, true, FromQuantity: false))], false, trade.Cause));
        }
        return result;

        // The record changed exactly these sides of the exchange and nothing else, and belongs to no other exchange.
        bool Whole(ISidedEvidence trade, string name)
        {
            if (whole.TryGetValue((trade.Lead, name), out var known)) return known;
            using var cmd = SqliteRuntime.Command(db, """
                SELECT q.asset,sum(q.after_qty-q.before_qty) FROM Observations o JOIN QuantityChanges q ON q.commit_id=o.commit_id
                WHERE o.stable_id=$name AND o.commit_id<=$fence AND o.has_gap=0 GROUP BY q.asset HAVING sum(q.after_qty-q.before_qty)<>0
                """, ("$name", name), ("$fence", fence));
            using var rows = cmd.ExecuteReader(); var changes = new List<(string, long)>(); while (rows.Read()) changes.Add((rows.GetString(0), rows.GetInt64(1)));
            return whole[(trade.Lead, name)] = changes.Count > 0 && changes.ToHashSet().SetEquals(trade.Sides.Where(side => side.Record == name).Select(side => (LedgerKeys.Asset(side.Asset), side.Change)));
        }
    }

    private static ISidedEvidence? Sided(string payload)
    {
        try { return ReadEvidence.Read(JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json)) as ISidedEvidence; }
        catch (JsonException) { return null; }
    }

    private static CauseLog? Purchase(string payload)
    {
        try
        {
            return JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json) is { ContractVersion: "cause-log/v1" } original &&
                JsonSerializer.Deserialize<CauseLog>(original.Evidence, SqliteRuntime.Json) is { } log && CauseLogContracts.IsValid(log) && CauseLogContracts.Cause(log.LogId) == FlowCause.MarketPurchase ? log : null;
        }
        catch (JsonException) { return null; }
    }
}
