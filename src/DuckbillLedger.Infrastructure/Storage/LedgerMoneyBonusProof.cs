using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

internal static partial class LedgerWriter
{
    internal static string CauseLogClaimSql(int ordinal)
    {
        if (ordinal is < 0 or >= MoneyBonusSet.MaximumLogs) throw new ArgumentOutOfRangeException(nameof(ordinal));
        return $"""
            SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.stable_id<>$current
              AND json_extract(o.payload,'$.Flows[{ordinal}].CauseObservation')=$log
              AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1) LIMIT 1
            """;
    }

    internal static string CauseReceiptClaimSql(int ordinal)
    {
        if (ordinal is < 0 or >= MoneyBonusSet.MaximumLogs) throw new ArgumentOutOfRangeException(nameof(ordinal));
        return $"""
            SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.session=$s AND o.stable_id<>$current
              AND json_extract(o.payload,'$.Flows[{ordinal}].ReceiptId')=$receipt
              AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1) LIMIT 1
            """;
    }

    private static bool CauseLogAlreadyClaimed(SqliteConnection db, CaptureEnvelope envelope, CauseLog log)
    {
        // Separate equality seeks preserve the optional expression indexes. A combined OR
        // can make SQLite scan every prior interpretation on each write (quadratic history).
        for (var ordinal = 0; ordinal < MoneyBonusSet.MaximumLogs; ordinal++)
        {
            using var claim = SqliteRuntime.Command(db, CauseLogClaimSql(ordinal),
                ("$current", envelope.Id.ToString()), ("$log", log.Id.ToString()));
            if (claim.ExecuteScalar() is not null) return true;
        }
        if (!MoneyBonusSet.TouchesGil(log)) return false;
        // Legacy interpretations use one receipt and notification sets at most four. Seek every
        // possible distinct receipt without scanning the entire money-flow history.
        for (var ordinal = 0; ordinal < MoneyBonusSet.MaximumLogs; ordinal++)
        {
            using var receipt = SqliteRuntime.Command(db, CauseReceiptClaimSql(ordinal), ("$s", envelope.Id.Session.ToString("N")),
                ("$current", envelope.Id.ToString()), ("$receipt", log.Receipt.ToString()));
            if (receipt.ExecuteScalar() is not null) return true;
        }
        return false;
    }

    private static bool ValidMoneyBonusProof(SqliteConnection db, CaptureEnvelope envelope)
    {
        if (envelope.Id.Source != CauseLogContracts.FlowSource || !envelope.Updates.IsEmpty ||
            envelope.Flows.Length is < 2 or > MoneyBonusSet.MaximumLogs) return false;
        var first = envelope.Flows[0];
        if (first.QuantityObservation is null) return false;
        CaptureEnvelope? quantity;
        using (var parent = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE stable_id=$q AND session=$s AND source=$source",
            ("$q", first.QuantityObservation), ("$s", envelope.Id.Session.ToString("N")), ("$source", CharacterInventoryProjector.Source)))
        {
            if (parent.ExecuteScalar() is not string payload) return false;
            try { quantity = JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json); }
            catch (JsonException) { return false; }
        }
        if (quantity is null || quantity.Character != envelope.Character || quantity.Id.ToString() != first.QuantityObservation ||
            quantity.ObservedAt != envelope.ObservedAt || quantity.MonotonicTicks != envelope.MonotonicTicks) return false;
        var logs = new List<CauseLog>();
        foreach (var leg in envelope.Flows)
        {
            if (leg.QuantityObservation != first.QuantityObservation || leg.CauseObservation is null ||
                leg.Confidence != Confidence.Estimated || !leg.QuantityVerified || leg.Kind != FlowKind.Acquisition || leg.IsOutflow ||
                !leg.IsCurrency || leg.ReceiptLeg != 0) return false;
            using var query = SqliteRuntime.Command(db, "SELECT payload,observed,monotonic FROM Observations WHERE stable_id=$l AND session=$s AND source=$source",
                ("$l", leg.CauseObservation), ("$s", envelope.Id.Session.ToString("N")), ("$source", CauseLogContracts.LogSource));
            using var row = query.ExecuteReader();
            if (!row.Read() || row.IsDBNull(0)) return false;
            CauseLog? log;
            try
            {
                var original = JsonSerializer.Deserialize<CaptureEnvelope>(row.GetString(0), SqliteRuntime.Json);
                if (original is null || !original.IsValid || original.Character != envelope.Character || original.ContractVersion != "cause-log/v1" ||
                    !original.Updates.IsEmpty || !original.Flows.IsEmpty || original.Equipment is not null ||
                    original.ObservedAt.UtcTicks != row.GetInt64(1) || original.MonotonicTicks != row.GetInt64(2)) return false;
                log = JsonSerializer.Deserialize<CauseLog>(original.Evidence, SqliteRuntime.Json);
                if (log is null || original.Id != log.Id || original.ObservedAt != log.ObservedAt || original.MonotonicTicks != log.MonotonicTicks) return false;
            }
            catch (JsonException) { return false; }
            row.Close();
            if (log is null || !MoneyBonusSet.IsMember(log) || log.Id.ToString() != leg.CauseObservation ||
                leg.Asset != log.Asset || leg.Quantity != log.Quantity || leg.Cause != CauseLogContracts.Cause(log) ||
                leg.ReceiptId != log.Receipt || CauseLogAlreadyClaimed(db, envelope, log)) return false;
            logs.Add(log);
        }
        if (envelope.ContractVersion != MoneyBonusSet.VersionFor(logs) || !MoneyBonusSet.Matches(quantity, logs) || !MoneyBonusSet.TryWallet(quantity, out var domain, out var wallet) ||
            envelope.Flows.Any(leg => leg.Domain != domain || leg.Name != wallet!.Name)) return false;
        var amount = wallet!.After - wallet.Before!.Value;
        if (!ValidQuantityProof(db, envelope, first with { Quantity = amount })) return false;
        using (var claim = SqliteRuntime.Command(db, """
            SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.stable_id<>$current
              AND json_extract(o.payload,'$.Flows[0].QuantityObservation')=$q
              AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1 AND f.domain=$d AND f.asset=$a) LIMIT 1
            """, ("$current", envelope.Id.ToString()), ("$q", first.QuantityObservation), ("$d", domain.ToString()), ("$a", LedgerKeys.Asset(first.Asset))))
            if (claim.ExecuteScalar() is not null) return false;
        return RecheckMoneyBonusGraph(db, envelope, quantity, logs);
    }

    private static bool RecheckMoneyBonusGraph(SqliteConnection db, CaptureEnvelope envelope, CaptureEnvelope quantity, List<CauseLog> expected)
    {
        // Same process clock as Framework/worker. Reconstruct the bounded persisted candidate
        // graph including younger quantities. Already consumed originals do not compete again.
        var frequency = Stopwatch.Frequency;
        if (quantity.MonotonicTicks > long.MaxValue - frequency * 3) return false;
        var from = Math.Max(0, quantity.MonotonicTicks - frequency * 3);
        var through = quantity.MonotonicTicks + frequency * 2;
        var matcher = new CharacterCauseMatcher(frequency);
        matcher.Begin(new(envelope.Id.Session, envelope.Character));
        using var query = SqliteRuntime.Command(db, """
            SELECT CASE WHEN length(o.payload)<=4194304 THEN o.payload ELSE NULL END,o.source,o.monotonic,o.observed,o.stable_id,
              CASE WHEN length(o.evidence)<=4096 THEN o.evidence ELSE NULL END
            FROM Observations o WHERE o.session=$s AND o.monotonic>=$from AND o.monotonic<=$through
              AND o.source IN('character-current-view/v1','character-keyitems-view/v1','character-armoury-view/v1','character-cause/log/v1')
            ORDER BY o.commit_id LIMIT 257
            """, ("$s", envelope.Id.Session.ToString("N")), ("$from", from), ("$through", through));
        using var rows = query.ExecuteReader();
        var count = 0; long bytes = 0;
        while (rows.Read())
        {
            if (++count > CharacterCauseMatcher.Capacity * 2 || rows.IsDBNull(0) || rows.IsDBNull(5)) return false;
            var payload = rows.GetString(0); bytes += payload.Length * 2L;
            if (bytes > CharacterCauseMatcher.MaximumBytes) return false;
            CaptureEnvelope? original;
            try { original = JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json); }
            catch (JsonException) { return false; }
            if (original is null || !original.IsValid || original.Character != envelope.Character || original.Id.ToString() != rows.GetString(4) ||
                original.Id.Source != rows.GetString(1) || original.Evidence != rows.GetString(5) ||
                original.MonotonicTicks != rows.GetInt64(2) || original.ObservedAt.UtcTicks != rows.GetInt64(3)) return false;
            if (ReadEvidence.IsOriginal(original.ContractVersion))
            {
                if (ReadEvidence.Read(original) is not { } move) return false;
                if (!ClaimedOnce(db, CauseLogClaimSql(0), ("$current", envelope.Id.ToString()), ("$log", move.Id.ToString())) && !matcher.AddMove(move)) return false;
            }
            else if (original.Id.Source == CauseLogContracts.LogSource)
            {
                CauseLog? log;
                try { log = JsonSerializer.Deserialize<CauseLog>(original.Evidence, SqliteRuntime.Json); }
                catch (JsonException) { return false; }
                if (log is null || !CauseLogContracts.IsValid(log) || log.Id != original.Id || log.MonotonicTicks != original.MonotonicTicks ||
                    !original.Updates.IsEmpty || !original.Flows.IsEmpty || original.Equipment is not null ||
                    log.ObservedAt != original.ObservedAt || original.ContractVersion != "cause-log/v1") return false;
                if (!CauseLogAlreadyClaimed(db, envelope, log) && !matcher.AddLog(log)) return false;
            }
            else
            {
                if (original.Updates.Any(update => update.IsBaseline || !update.Verified))
                { if (original.MonotonicTicks >= quantity.MonotonicTicks) return false; continue; }
                using var consumed = SqliteRuntime.Command(db, """
                    SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.stable_id<>$current
                      AND json_extract(o.payload,'$.Flows[0].QuantityObservation')=$q
                      AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1) LIMIT 1
                    """, ("$current", envelope.Id.ToString()), ("$q", original.Id.ToString()));
                if (consumed.ExecuteScalar() is null && !matcher.AddQuantity(original)) return false;
            }
        }
        var result = matcher.Advance(through).SingleOrDefault(candidate => MoneyBonusSet.IsSet(candidate.ContractVersion) &&
            candidate.Flows[0].QuantityObservation == quantity.Id.ToString());
        return result is not null && result.Flows.Length == expected.Count &&
            result.Flows.Select(leg => leg.CauseObservation).ToHashSet(StringComparer.Ordinal).SetEquals(expected.Select(log => log.Id.ToString()));
    }
}
