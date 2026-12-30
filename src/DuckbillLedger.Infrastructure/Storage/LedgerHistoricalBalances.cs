using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    private readonly record struct BalanceEvent(long Commit, long Observed, int UpdateOrdinal, int? ValueOrdinal,
        long? Quantity, HistoricalBalanceStatus Status);
    private readonly record struct BalanceLabel(bool? Baseline, string? Name, bool? Currency);

    public Task<HistoricalBalancePage> HistoricalBalancesAsync(HistoryRange range, AssetKey asset, LedgerDomain domain,
        StatisticsPeriod period, TimeZoneInfo timeZone, DateTimeOffset? windowToUtc = null, long? fence = null,
        Guid? dataset = null, Guid? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        if (!range.IsValid || !asset.IsValid || !domain.IsValid ||
            domain.Kind == "character" && domain.OwnerId != Character.ContentId || !Enum.IsDefined(period) || fence < 0)
            throw new ArgumentException("Invalid historical balance request.");
        var end = (windowToUtc ?? range.ToUtc).ToUniversalTime();
        if (end <= range.FromUtc || end > range.ToUtc) throw new ArgumentException("Historical balance window is outside the range.");
        var buckets = StatisticsBuckets(range.FromUtc, end, period, timeZone);
        var start = At(buckets.Min(b => b[0]));
        var boundaries = buckets.Select(b => b[1]).Append(start.UtcTicks).Order().ToArray();
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Historical balance source changed; refresh the query.");
            var maximum = HistoryFence(db, fence);
            var samples = new BalanceEvent?[boundaries.Length];
            var conflictUntil = new int[boundaries.Length];
            using var original = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE commit_id=$commit", ("$commit", 0L));
            if (maximum > 0 && SqliteRuntime.Long(db, "SELECT EXISTS(SELECT 1 FROM Observations WHERE observed<$end AND commit_id<=$fence)",
                    ("$end", end.UtcTicks), ("$fence", maximum)) != 0)
                CollectBalanceEvents(db, original, asset, domain, maximum, boundaries, samples, conflictUntil, cancellationToken);

            // Prefix over eligible buckets, by commit, never by observation timestamp.
            // At most 129 selected originals need to supply a label, even for a long history.
            var points = ImmutableArray.CreateBuilder<HistoricalBalancePoint>(boundaries.Length);
            BalanceEvent? current = null;
            var fallback = $"{asset.Namespace} {asset.Id}";
            BalanceLabel label = default;
            int conflictEnd = 0;
            for (var i = 0; i < boundaries.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                conflictEnd = Math.Max(conflictEnd, conflictUntil[i]);
                if (samples[i] is { } sample && (current is null || sample.Commit > current.Value.Commit))
                {
                    current = sample;
                    label = sample.Status == HistoricalBalanceStatus.MissingOriginal ? default :
                        ReadBalanceLabel(original, sample, asset, domain);
                }
                var boundary = At(boundaries[i]);
                var conflict = i < conflictEnd;
                points.Add(new(boundary, TimeZoneInfo.ConvertTime(boundary, timeZone), conflict ? null : current?.Quantity,
                    conflict ? HistoricalBalanceStatus.ClockConflict : current?.Status ?? HistoricalBalanceStatus.NeverObserved,
                    current is { } value ? At(value.Observed) : null, current?.Commit, label.Name ?? fallback, label.Currency, label.Baseline == true));
            }
            return new HistoricalBalancePage(actualDataset, actualRevision, maximum, asset, domain, range, period, timeZone.Id,
                timeZone.ToSerializedString(), start, end, points.ToImmutable(), start > range.FromUtc ? start : null);
        }, cancellationToken);
    }

    private static void CollectBalanceEvents(SqliteConnection db, SqliteCommand original, AssetKey asset, LedgerDomain domain,
        long fence, long[] boundaries, BalanceEvent?[] samples, int[] conflictUntil, CancellationToken cancellationToken)
    {
        // Stream the writer's decisions, including unrelated updates for clock-order checks.
        // Only an applied complete update can prove absence. A missing payload needs an
        // explicit unknown cut, even if its normalized row is not about this asset.
        const string sql = """
            SELECT d.commit_id,d.ordinal,o.observed,
                CASE d.message WHEN 'applied' THEN 0 WHEN 'unverified quantity evidence' THEN 1 ELSE 2 END,
                q.ordinal,q.after_qty,q.applied,
                CASE WHEN q.ordinal IS NULL THEN CASE WHEN o.payload IS NULL THEN -1 WHEN o.kind='Baseline' THEN 1 ELSE 0 END END,
                o.quantity_count
            FROM Decisions d JOIN Observations o ON o.commit_id=d.commit_id
            LEFT JOIN QuantityChanges q ON q.commit_id=d.commit_id AND q.domain=$domain AND q.asset=$asset
            WHERE d.domain IN($domain,'*') AND d.ordinal<1000000 AND d.commit_id<=$fence
            ORDER BY d.commit_id
            """;
        using var command = SqliteRuntime.Command(db, sql, ("$domain",domain.ToString()), ("$asset",LedgerKeys.Asset(asset)), ("$fence",fence));
        using var rows = command.ExecuteReader();
        var latestBucket = 0;
        while (rows.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observed = rows.GetInt64(2);
            // The first eligible endpoint is strictly later than the observation.
            var index = Array.BinarySearch(boundaries, observed);
            var bucket = index < 0 ? ~index : index + 1;
            if (bucket < latestBucket) conflictUntil[bucket] = Math.Max(conflictUntil[bucket], latestBucket);
            else latestBucket = bucket;
            if (bucket == boundaries.Length) continue;
            var status = rows.GetInt32(3) switch
            {
                0 => HistoricalBalanceStatus.LastKnown,
                1 => HistoricalBalanceStatus.Unverified,
                _ => HistoricalBalanceStatus.Gap
            };
            var sample = new BalanceEvent(rows.GetInt64(0), observed, rows.GetInt32(1),
                rows.IsDBNull(4) ? null : rows.GetInt32(4), null, status);
            if (status == HistoricalBalanceStatus.LastKnown)
            {
                if (sample.ValueOrdinal is not null)
                    sample = rows.GetInt32(6) != 0 ? sample with { Quantity = rows.GetInt64(5) } :
                        sample with { Status = HistoricalBalanceStatus.Unverified };
                else
                {
                    var kind = rows.GetInt32(7);
                    if (kind == 0) continue;
                    // A different domain may be the only baseline in this observation.
                    var proof = kind == 1 ? ReadBalanceLabel(original, sample, asset, domain, rows.GetInt32(8)).Baseline : null;
                    if (proof == false) continue;
                    sample = proof == true ? sample with { Quantity = 0 } : sample with { Status = HistoricalBalanceStatus.MissingOriginal };
                }
            }
            samples[bucket] = sample;
        }
    }

    // Map the normalized ordinal back to its own domain. Never infer a baseline
    // from truthy text/numbers, a missing Values array, or another domain's update.
    private static BalanceLabel ReadBalanceLabel(SqliteCommand original, BalanceEvent sample, AssetKey asset,
        LedgerDomain domain, int? originalQuantityCount = null)
    {
        original.Parameters["$commit"].Value = sample.Commit;
        if (original.ExecuteScalar() is not string payload) return default;
        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("Updates", out var updates) || updates.ValueKind != JsonValueKind.Array) return default;
            if (originalQuantityCount is { } expected)
            {
                var total = 0;
                foreach (var part in updates.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("Values", out var list) ||
                        list.ValueKind != JsonValueKind.Array) return default;
                    total = checked(total + list.GetArrayLength());
                }
                if (total != expected) return default;
            }
            var offset = 0;
            foreach (var update in updates.EnumerateArray())
            {
                if (update.ValueKind != JsonValueKind.Object || !update.TryGetProperty("Values",out var values) ||
                    values.ValueKind != JsonValueKind.Array) return default;
                if (offset != sample.UpdateOrdinal)
                {
                    offset += Math.Max(1,values.GetArrayLength());
                    if (offset > sample.UpdateOrdinal) return default;
                    continue;
                }
                if (!update.TryGetProperty("Domain",out var location) || location.Deserialize<LedgerDomain>(SqliteRuntime.Json) != domain)
                    return default;
                var baseline = BalanceFlag(update, "IsBaseline");
                if (sample.ValueOrdinal is not { } valueOrdinal)
                {
                    if (baseline != true) return new(baseline, null, null);
                    if (BalanceFlag(update,"Verified") != true) return default;
                    foreach (var item in values.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Asset",out var identity)) return default;
                        var stored = identity.Deserialize<AssetKey>(SqliteRuntime.Json);
                        if (!stored.IsValid || stored == asset) return default;
                    }
                    return new(true, null, null);
                }
                var index = valueOrdinal - offset;
                if (index < 0 || index >= values.GetArrayLength()) return default;
                var value = values[index];
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("Asset",out var key) ||
                    key.Deserialize<AssetKey>(SqliteRuntime.Json) != asset) return default;
                var name = value.TryGetProperty("Name", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                return new(baseline, name, BalanceFlag(value, "IsCurrency"));
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException)
        {
            // An unreadable legacy label cannot erase an explicitly applied normalized quantity.
        }
        return default;
    }

    private static bool? BalanceFlag(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;
}
