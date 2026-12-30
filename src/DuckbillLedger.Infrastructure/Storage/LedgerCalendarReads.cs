using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // Calendar boundaries are calculated by StatisticsBuckets in the caller's
    // time zone. Decode these few half-open intervals once per SQL statement.
    internal const string CalendarBucketsSql = """
        buckets AS MATERIALIZED (
            SELECT CAST(json_extract(value,'$[0]') AS INTEGER) start,
                   CAST(json_extract(value,'$[1]') AS INTEGER) finish FROM json_each($buckets))
        """;
    private const string WithinBucket = "o.observed>=b.start AND o.observed<b.finish";

    // This bounded probe changes the join order only. It never supplies a list
    // of allowed IDs or truncates the result. Only constant schema names enter SQL.
    private static bool FewCalendarRows(SqliteConnection db, string table, string index, string condition, object? key, long fence)
    {
        if (!HasFilterIndex(db, index)) return false;
        return SqliteRuntime.Long(db, $"""
            SELECT EXISTS(SELECT 1 FROM {table} INDEXED BY {index}
                WHERE {condition} AND commit_id<=$maxCommit LIMIT 1 OFFSET {FilterCandidateLimit})
            """, ("$key", key), ("$maxCommit", fence)) == 0;
    }

    private static string CalendarObservations(SqliteConnection db, bool money = false)
    {
        // Same rows from either index. ix_money also holds the first source and unit.
        var index = money && HasFilterIndex(db, "ix_money") ? "ix_money" : HasFilterIndex(db, "ix_observed") ? "ix_observed" : null;
        return index is not null ? $"buckets b CROSS JOIN Observations o INDEXED BY {index} ON {WithinBucket}"
            : $"Observations o CROSS JOIN buckets b ON {WithinBucket}";
    }

    internal static string CalendarLegs(SqliteConnection db, bool quantities, uint? itemId, string? domain, long fence, bool money = false)
    {
        var table = quantities ? "QuantityChanges" : "Flows";
        var alias = quantities ? "q" : "f";
        var prefix = quantities ? "ix_quantity_" : "ix_flow_";
        var byItem = prefix + "item";
        var byDomain = prefix + "domain";
        var index = itemId is { } id && FewCalendarRows(db, table, byItem, "item_id=$key", (long)id, fence) ? byItem :
            domain is not null && FewCalendarRows(db, table, byDomain, "domain=$key", domain, fence) ? byDomain : null;
        // Sparse items/locations should not walk every observation in a long
        // range. The caller supplies the identical item/domain on the selected leg.
        if (index is not null)
            return $"{table} {alias} INDEXED BY {index} CROSS JOIN Observations o ON o.commit_id={alias}.commit_id AND {alias}.commit_id<=$fence " +
                $"CROSS JOIN buckets b ON {WithinBucket}";
        // For dense selections, visit each non-overlapping time span once and
        // seek its legs by commit. No scan per period over the whole ledger.
        return $"{CalendarObservations(db, money)} CROSS JOIN {table} {alias} ON {alias}.commit_id=o.commit_id";
    }

    internal static string CalendarGaps(SqliteConnection db, long fence) =>
        FewCalendarRows(db, "Observations", "ix_history_gap", "has_gap=1", null, fence)
            ? $"Observations o INDEXED BY ix_history_gap CROSS JOIN buckets b ON {WithinBucket}"
            : CalendarObservations(db);
}
