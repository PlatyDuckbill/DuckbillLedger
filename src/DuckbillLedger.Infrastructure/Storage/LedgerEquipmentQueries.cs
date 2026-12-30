using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    public Task<EquipmentHistoryPage> EquipmentAsync(HistoryRange range, HistoryCursor? cursor = null, long? fence = null,
        Guid? dataset = null, Guid? revision = null, int pageSize = 50, CancellationToken cancellationToken = default, LedgerDomain? domain = null)
    {
        var selection = domain ?? new LedgerDomain("character", Character.ContentId, EquipmentObservation.Container);
        if (!range.IsValid || pageSize is < 1 or > 200 || fence < 0 || cursor is { Commit: <= 0 } || selection.Kind != "character" ||
            selection.OwnerId != Character.ContentId || EquipmentObservation.MaximumSlotsFor(selection.Container) == 0) throw new ArgumentException("Invalid equipment history request.");
        return ReadAsync(db =>
        {
            var actualDataset = LedgerSchema.Validate(db, Character, Purpose); var actualRevision = Revision(db);
            if (dataset is not null && dataset != actualDataset || revision is not null && revision != actualRevision)
                throw new InvalidOperationException("Equipment source changed; refresh the query.");
            var maximum = fence ?? LedgerWriter.MaximumCommit(db);
            if (!LedgerEquipment.Exists(db)) return new EquipmentHistoryPage(actualDataset, actualRevision, maximum, range, null, [], null, selection);
            const string columns = "e.commit_id,o.observed,e.domain,e.epoch,e.baseline,e.available,e.applied,e.reason,o.payload";
            var domainKey = selection.ToString();
            EquipmentSavedObservation? current = null;
            using (var command = SqliteRuntime.Command(db, $"SELECT {columns} FROM EquipmentObservations e JOIN Observations o ON o.commit_id=e.commit_id WHERE e.domain=$d AND e.commit_id<=$f ORDER BY e.commit_id DESC LIMIT 1", ("$d", domainKey), ("$f", maximum)))
            using (var rows = command.ExecuteReader()) if (rows.Read()) current = SavedEquipment(rows);
            using var history = SqliteRuntime.Command(db, $"""
                SELECT {columns} FROM EquipmentObservations e JOIN Observations o ON o.commit_id=e.commit_id
                WHERE e.domain=$d AND e.commit_id<=$f AND o.observed>=$from AND o.observed<$to
                AND ($last IS NULL OR o.observed<$last OR (o.observed=$last AND e.commit_id<$commit))
                ORDER BY o.observed DESC,e.commit_id DESC LIMIT $limit
                """, ("$d", domainKey), ("$f", maximum), ("$from", range.FromUtc.UtcTicks), ("$to", range.ToUtc.UtcTicks),
                ("$last", cursor?.ObservedTicks), ("$commit", cursor?.Commit), ("$limit", pageSize + 1));
            using var reader = history.ExecuteReader(); var result = ImmutableArray.CreateBuilder<EquipmentSavedObservation>();
            while (reader.Read()) result.Add(SavedEquipment(reader));
            var more = result.Count > pageSize; if (more) result.RemoveAt(pageSize);
            var last = result.Count > 0 ? result[^1] : null;
            return new EquipmentHistoryPage(actualDataset, actualRevision, maximum, range, current, result.ToImmutable(),
                more && last is not null ? new(last.ObservedAt.UtcTicks, last.Commit) : null, selection);
        }, cancellationToken);
    }

    private static EquipmentSavedObservation SavedEquipment(SqliteDataReader row)
    {
        EquipmentObservation? original = null;
        if (!row.IsDBNull(8))
        {
            try { var envelope = JsonSerializer.Deserialize<CaptureEnvelope>(row.GetString(8), SqliteRuntime.Json); original = envelope is { IsValid: true } ? envelope.Equipment : null; }
            catch (JsonException) { }
        }
        var domain = LedgerKeys.ParseDomain(row.GetString(2)); var available = row.GetInt32(5) != 0; var reason = row.GetString(7);
        if (original is not null && (!original.IsValid || original.Domain != domain || original.Epoch != row.GetInt64(3) || original.IsBaseline != (row.GetInt32(4) != 0))) original = null;
        if (available && original is not { Available: true }) { available = false; reason = "equipment original snapshot missing or invalid"; }
        return new(row.GetInt64(0), At(row.GetInt64(1)), domain, row.GetInt64(3), row.GetInt32(4) != 0,
            available, row.GetInt32(6) != 0, reason, original);
    }
}
