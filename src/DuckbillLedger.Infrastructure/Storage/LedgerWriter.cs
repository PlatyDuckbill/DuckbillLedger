using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Core.Capture;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

internal sealed record QueuedCapture(CaptureEnvelope Envelope, long Ticket, long Bytes);
internal sealed record PendingGap(string Domain, long BlockTicket, long Signals, string Reason, bool EquipmentOnly = false);
internal sealed class LedgerWriteHooks
{
    public Action? BeforeTransaction { get; init; }
    public Action<int>? AfterObservation { get; init; }
    public Action? AfterStopped { get; init; }
}

internal static partial class LedgerWriter
{
    internal const string CraftParentClaimSql = """
        SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.stable_id<>$current
        AND json_extract(o.payload,'$.Flows[0].QuantityObservation')=$q
        AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1) LIMIT 1
        """;
    public static long MaximumCommit(SqliteConnection db) => SqliteRuntime.Long(db, "SELECT coalesce(max(commit_id),0) FROM Observations");

    public static long Write(SqliteConnection db, LedgerSession session, IReadOnlyList<QueuedCapture> captures,
        IReadOnlyList<PendingGap> gaps, LedgerWriteHooks? hooks)
    {
        hooks?.BeforeTransaction?.Invoke();
        using var transaction = new SqliteUnitOfWork(db);
        foreach (var gap in gaps) WriteGap(db, session, gap);
        var count = 0;
        foreach (var capture in captures)
        {
            Apply(db, capture);
            hooks?.AfterObservation?.Invoke(++count);
        }
        var maximum = MaximumCommit(db);
        transaction.Commit();
        return maximum;
    }

    public static void WriteGap(SqliteConnection db, LedgerSession session, PendingGap gap)
    {
        var evidence = $"{gap.Reason}; gap_signals={gap.Signals}; intermediate changes unknown; requires a new complete verified baseline";
        var commit = Insert(db, new(session.Id, "$gap/" + Guid.NewGuid().ToString("N"), DateTime.UtcNow.Ticks), DateTimeOffset.UtcNow,
            null, 0, gap.EquipmentOnly ? "EquipmentGap" : "Gap", evidence, Confidence.Unclassified, true, 0, 0, null, Guid.NewGuid().ToString("N"));
        if (gap.EquipmentOnly)
        {
            LedgerEquipment.Gap(db, session, gap.Domain, commit, gap.BlockTicket, evidence);
            SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,0,$d,$r)", ("$c", commit), ("$d", "equipment/" + gap.Domain), ("$r", evidence));
            return;
        }
        if (gap.Domain == "*") LedgerEquipment.GlobalGap(db, session, commit, gap.BlockTicket, evidence);
        if (gap.Domain == "*")
            SqliteRuntime.Execute(db, "UPDATE Domains SET coverage=1,reason=$r,last_commit=$c,block_ticket=max(block_ticket,$b)",
                ("$r", evidence), ("$c", commit), ("$b", gap.BlockTicket));
        else
            SqliteRuntime.Execute(db, """
                INSERT INTO Domains VALUES($d,$s,'',0,0,1,$r,$c,$b)
                ON CONFLICT(domain) DO UPDATE SET session=$s,coverage=1,reason=$r,last_commit=$c,block_ticket=max(Domains.block_ticket,$b)
                """, ("$d", gap.Domain), ("$s", session.Id.ToString("N")), ("$r", evidence), ("$c", commit), ("$b", gap.BlockTicket));
        SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,0,$d,$r)", ("$c", commit), ("$d", gap.Domain), ("$r", evidence));
    }

    private static void Apply(SqliteConnection db, QueuedCapture capture)
    {
        var e = capture.Envelope;
        var payload = JsonSerializer.Serialize(e, SqliteRuntime.Json);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        using (var duplicate = SqliteRuntime.Command(db, "SELECT hash FROM Observations WHERE stable_id=$id", ("$id", e.Id.ToString())))
        {
            var oldHash = duplicate.ExecuteScalar() as string;
            if (oldHash is not null)
            {
                if (oldHash != hash) throw new InvalidDataException("An observation ID was reused with different content. Original preserved.");
                return;
            }
        }
        if (LedgerAnnotations.IsAnnotation(e.Id.Source) && LedgerAnnotations.Replayed(db, e)) return;
        if (LedgerUserLinks.IsLink(e.Id.Source) && LedgerUserLinks.Replayed(db, e)) return;
        var confidence = e.Flows.IsEmpty ? Confidence.Unclassified : e.Flows.Min(f => f.Confidence);
        var commit = Insert(db, e.Id, e.ObservedAt, e.OccurredAt, e.MonotonicTicks,
            LedgerAnnotations.IsAnnotation(e.Id.Source) ? "Annotation" : LedgerUserLinks.IsLink(e.Id.Source) ? "UserLink" : e.Equipment is not null ? "Equipment" : e.Updates.Any(u => u.IsBaseline) ? "Baseline" : e.Flows.IsEmpty ? "Observation" : "Flow",
            e.Evidence, confidence, false, e.Updates.Sum(u => u.Values.Length), e.Flows.Length, payload, hash);
        if (LedgerAnnotations.IsAnnotation(e.Id.Source)) { LedgerAnnotations.Apply(db, e, commit); return; }
        if (LedgerUserLinks.IsLink(e.Id.Source)) { LedgerUserLinks.Apply(db, e, commit); return; }
        if (e.Equipment is not null) { LedgerEquipment.Apply(db, e, capture.Ticket, commit); return; }
        var ordinal = 0;
        var appliedDomains = new HashSet<LedgerDomain>();
        foreach (var update in e.Updates)
        {
            var decision = ApplyDomain(db, e, update, capture.Ticket, commit);
            if (decision == "applied") appliedDomains.Add(update.Domain);
            else SqliteRuntime.Execute(db, "UPDATE Observations SET has_gap=1 WHERE commit_id=$c", ("$c", commit));
            SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,$o,$d,$r)",
                ("$c", commit), ("$o", ordinal), ("$d", update.Domain.ToString()), ("$r", decision));
            foreach (var value in update.Values)
            {
                SqliteRuntime.Execute(db, "INSERT INTO QuantityChanges VALUES($c,$o,$d,$a,$i,$b,$n,$ap,$r)",
                    ("$c", commit), ("$o", ordinal++), ("$d", update.Domain.ToString()), ("$a", LedgerKeys.Asset(value.Asset)),
                    ("$i", (long)value.Asset.Id), ("$b", value.Before), ("$n", value.After),
                    ("$ap", decision == "applied" ? 1 : 0), ("$r", decision));
            }
            // Empty baselines still need a unique decision ordinal.
            if (update.Values.IsEmpty) ordinal++;
        }
        ordinal = 0;
        bool? fullCauseProof = null, saleProof = null;
        foreach (var flow in e.Flows)
        {
            // Pure flow evidence may supplement a previously verified quantity interval. It does
            // not apply a balance and must carry its own adapter's quantity verification contract.
            var verified = flow.QuantityVerified && (e.Updates.IsEmpty || appliedDomains.Contains(flow.Domain)) &&
                !e.Updates.Any(u => u.Domain == flow.Domain && u.IsBaseline);
            if (e.Id.Source == MarketSales.Source) verified &= saleProof ??= MarketSales.Proven(e);
            var causeLinked = flow.QuantityObservation is not null || e.Id.Source == CauseLogContracts.FlowSource;
            var causeValid = !causeLinked || (fullCauseProof ??= ValidCauseProof(db, e, e.Flows[0])) == true;
            if (!causeValid)
            {
                verified = false;
                SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,$o,$d,'cause link rejected: missing, foreign, unapplied or mismatched quantity/log evidence')",
                    ("$c", commit), ("$o", 2_000_000 + ordinal), ("$d", flow.Domain.ToString()));
            }
            if (verified && flow.Confidence == Confidence.Confirmed && flow.ReceiptId is { } receipt)
            {
                var flowHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(flow, SqliteRuntime.Json))));
                using var claim = SqliteRuntime.Command(db, "SELECT hash FROM FlowReceipts WHERE session=$s AND receipt=$r AND leg=$leg",
                    ("$s", e.Id.Session.ToString("N")), ("$r", receipt.ToString("N")), ("$leg", flow.ReceiptLeg));
                var existing = claim.ExecuteScalar() as string;
                if (existing is not null)
                {
                    if (existing != flowHash) throw new InvalidDataException("Receipt leg reused with different content. Original preserved.");
                    verified = false;
                    SqliteRuntime.Execute(db, "INSERT INTO Decisions VALUES($c,$o,$d,'duplicate receipt leg; excluded from totals')",
                        ("$c", commit), ("$o", 1_000_000 + ordinal), ("$d", flow.Domain.ToString()));
                }
                else SqliteRuntime.Execute(db, "INSERT INTO FlowReceipts VALUES($s,$r,$leg,$h)",
                    ("$s", e.Id.Session.ToString("N")), ("$r", receipt.ToString("N")), ("$leg", flow.ReceiptLeg), ("$h", flowHash));
            }
            SqliteRuntime.Execute(db, "INSERT INTO Flows VALUES($c,$o,$d,$a,$i,$n,$cu,$k,$q,$co,$v,$e,$out)",
                ("$c", commit), ("$o", ordinal++), ("$d", flow.Domain.ToString()), ("$a", LedgerKeys.Asset(flow.Asset)),
                ("$i", (long)flow.Asset.Id), ("$n", flow.Name), ("$cu", flow.IsCurrency ? 1 : 0),
                ("$k", (int)flow.Kind), ("$q", flow.Quantity), ("$co", (int)flow.Confidence), ("$v", verified ? 1 : 0), ("$e", flow.Evidence), ("$out", flow.IsOutflow ? 1 : 0));
            if (!verified && (flow.QuantityObservation is not null || e.Id.Source == CauseLogContracts.FlowSource))
                SqliteRuntime.Execute(db, "UPDATE Observations SET confidence=0,has_gap=1 WHERE commit_id=$c", ("$c", commit));
        }
    }

    private static bool ValidCauseProof(SqliteConnection db, CaptureEnvelope envelope, FlowLeg flow)
    {
        if (MoneyBonusSet.IsSet(envelope.ContractVersion)) return ValidMoneyBonusProof(db, envelope);
        if (ReadEvidence.IsClassification(envelope.ContractVersion)) return ValidReadProof(db, envelope);
        if (envelope.Id.Source != CauseLogContracts.FlowSource || flow.CauseObservation is null || flow.QuantityObservation is null ||
            flow.Cause == FlowCause.Unspecified || envelope.Updates.Length != 0) return false;
        using var log = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE stable_id=$id AND session=$s AND source=$source",
            ("$id", flow.CauseObservation), ("$s", envelope.Id.Session.ToString("N")), ("$source", CauseLogContracts.LogSource));
        if (log.ExecuteScalar() is not string payload) return false;
        CauseLog? cause;
        try
        {
            var original = JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json);
            if (original is null || original.ContractVersion != "cause-log/v1" || original.Character != envelope.Character ||
                !original.Updates.IsEmpty || !original.Flows.IsEmpty || original.Equipment is not null) return false;
            cause = JsonSerializer.Deserialize<CauseLog>(original.Evidence, SqliteRuntime.Json);
            if (cause is null || original.Id != cause.Id || original.ObservedAt != cause.ObservedAt || original.MonotonicTicks != cause.MonotonicTicks) return false;
        }
        catch (JsonException) { return false; }
        if (cause is null || !CauseLogContracts.IsValid(cause) || cause.Id.Session != envelope.Id.Session || cause.Id.ToString() != flow.CauseObservation ||
            cause.Receipt != flow.ReceiptId) return false;
        // A numeric log original can justify only one accepted interpretation, regardless
        // of confidence or a new derived observation ID. Existing optional indexes cover
        // these lookups; no historical row, receipt hash or schema version is rewritten.
        if (CauseLogAlreadyClaimed(db, envelope, cause)) return false;
        if (envelope.ContractVersion == CraftRecipeMatch.Version) return ValidCraftProof(db, envelope, flow, cause);
        if (CauseLogContracts.Cause(cause) != flow.Cause) return false;
        // Recheck the entire numeric parent, not merely the submitted legs. Otherwise a
        // forged receipt could omit another location's same-asset change or currency leg.
        var itemElsewhere = false;
        using (var parent = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE stable_id=$q AND session=$s",
            ("$q", flow.QuantityObservation), ("$s", envelope.Id.Session.ToString("N"))))
        {
            if (parent.ExecuteScalar() is not string quantityPayload) return false;
            try
            {
                var q = JsonSerializer.Deserialize<CaptureEnvelope>(quantityPayload, SqliteRuntime.Json);
                if (q is null || !q.IsValid || q.Character != envelope.Character || q.Id.ToString() != flow.QuantityObservation ||
                    !CauseQuantityMatch.Matches(q, cause)) return false;
                itemElsewhere = CauseQuantityMatch.ItemElsewhere(q, cause);
            }
            catch (JsonException) { return false; }
        }
        var direction = CauseLogContracts.Direction(flow.Cause);
        long itemTotal = 0, secondaryTotal = 0;
        var secondary = CauseLogContracts.SecondaryAsset(cause);
        var secondaryQuantity = CauseLogContracts.SecondaryQuantity(cause);
        var seen = new HashSet<(LedgerDomain, AssetKey)>();
        foreach (var leg in envelope.Flows)
        {
            if (!leg.QuantityVerified || !seen.Add((leg.Domain, leg.Asset)) || leg.QuantityObservation != flow.QuantityObservation || leg.CauseObservation != flow.CauseObservation ||
                leg.ReceiptId != flow.ReceiptId || leg.Cause != flow.Cause ||
                (flow.Cause != FlowCause.ItemUse || cause.LogId != 535) && leg.Confidence == Confidence.Confirmed) return false;
            var primary = leg.Asset == cause.Asset;
            if (!primary && leg.Asset != secondary) return false;
            var expectedDirection = primary ? direction : -direction;
            if (leg.IsCurrency != CauseLogContracts.IsCurrency(leg.Asset) || leg.IsOutflow != (expectedDirection < 0) ||
                leg.Kind != CauseLogContracts.Kind(flow.Cause, expectedDirection < 0)) return false;
            // A multi-location receipt is verified as a whole, before any of its legs count.
            if (!ValidQuantityProof(db, envelope, leg)) return false;
            // Separate notifications may share a quantity frame only for disjoint asset
            // changes. Different receipts/causes cannot count the same physical leg twice.
            using (var claimedQuantity = SqliteRuntime.Command(db, """
                SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.stable_id<>$current
                AND json_extract(o.payload,'$.Flows[0].QuantityObservation')=$q
                AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1 AND f.domain=$d AND f.asset=$a) LIMIT 1
                """, ("$current", envelope.Id.ToString()), ("$q", leg.QuantityObservation), ("$d", leg.Domain.ToString()), ("$a", LedgerKeys.Asset(leg.Asset))))
                if (claimedQuantity.ExecuteScalar() is not null) return false;
            // Bound each sum before addition, including adversarial/malformed supplementary records.
            if (!primary) { if (leg.Quantity > secondaryQuantity - secondaryTotal) return false; secondaryTotal += leg.Quantity; }
            else { if (leg.Quantity > cause.Quantity - itemTotal) return false; itemTotal += leg.Quantity; }
        }
        return itemTotal == (itemElsewhere ? 0 : cause.Quantity) && secondaryTotal == secondaryQuantity;
    }

    // The two saved originals must give exactly this classification again, and each may be used once.
    private static bool ValidReadProof(SqliteConnection db, CaptureEnvelope envelope)
    {
        if (envelope.Id.Source != CauseLogContracts.FlowSource || !envelope.Updates.IsEmpty || envelope.Flows.IsEmpty) return false;
        var first = envelope.Flows[0];
        if (Original(db, envelope, first.QuantityObservation) is not { } quantity || ReadEvidence.Read(Original(db, envelope, first.CauseObservation)) is not { } saved ||
            saved.Classification != envelope.ContractVersion || !saved.Matches(quantity) || !saved.Build(quantity, envelope.Id).Flows.SequenceEqual(envelope.Flows) ||
            ClaimedOnce(db, CauseLogClaimSql(0), ("$current", envelope.Id.ToString()), ("$log", saved.Id.ToString()))) return false;
        return envelope.Flows.All(flow => ValidQuantityProof(db, envelope, flow) && !ClaimedOnce(db, """
            SELECT 1 FROM Observations o WHERE o.source='character-causes/v1' AND o.stable_id<>$current
              AND json_extract(o.payload,'$.Flows[0].QuantityObservation')=$q
              AND EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=o.commit_id AND f.verified=1 AND f.domain=$d AND f.asset=$a) LIMIT 1
            """, ("$current", envelope.Id.ToString()), ("$q", flow.QuantityObservation), ("$d", flow.Domain.ToString()), ("$a", LedgerKeys.Asset(flow.Asset))));
    }

    private static CaptureEnvelope? Original(SqliteConnection db, CaptureEnvelope envelope, string? id)
    {
        using var query = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE stable_id=$id AND session=$s", ("$id", id), ("$s", envelope.Id.Session.ToString("N")));
        if (id is null || query.ExecuteScalar() is not string payload) return null;
        try { return JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json) is { } original && original.IsValid && original.Character == envelope.Character && original.Id.ToString() == id ? original : null; }
        catch (JsonException) { return null; }
    }

    private static bool ClaimedOnce(SqliteConnection db, string sql, params (string, object?)[] values)
    { using var claim = SqliteRuntime.Command(db, sql, values); return claim.ExecuteScalar() is not null; }

    private static bool ValidCraftProof(SqliteConnection db, CaptureEnvelope envelope, FlowLeg first, CauseLog log)
    {
        if (first.Cause != FlowCause.Crafting || first.QuantityObservation is null || CauseLogContracts.Cause(log.LogId) != FlowCause.CraftResult) return false;
        using var parent = SqliteRuntime.Command(db, "SELECT payload FROM Observations WHERE stable_id=$q AND session=$s AND source=$source",
            ("$q", first.QuantityObservation), ("$s", envelope.Id.Session.ToString("N")), ("$source", CharacterInventoryProjector.Source));
        if (parent.ExecuteScalar() is not string payload) return false;
        CaptureEnvelope? q;
        try { q = JsonSerializer.Deserialize<CaptureEnvelope>(payload, SqliteRuntime.Json); }
        catch (JsonException) { return false; }
        if (q is null || q.Character != envelope.Character || q.Id.ToString() != first.QuantityObservation ||
            !CraftRecipeMatch.TryMatch(q, log, out var parts) || parts.Length != envelope.Flows.Length) return false;
        // A previous accepted interpretation of this exact quantity parent must not be counted again.
        // The optional parent expression index is installed by the writer; no history is rewritten.
        using (var earlier = SqliteRuntime.Command(db, CraftParentClaimSql, ("$current", envelope.Id.ToString()), ("$q", first.QuantityObservation)))
            if (earlier.ExecuteScalar() is not null) return false;
        for (var i = 0; i < parts.Length; i++)
        {
            var leg = envelope.Flows[i]; var part = parts[i];
            if (leg.Cause != FlowCause.Crafting || leg.Confidence == Confidence.Confirmed || !leg.QuantityVerified ||
                leg.QuantityObservation != first.QuantityObservation || leg.CauseObservation != first.CauseObservation ||
                leg.ReceiptId != log.Receipt || leg.ReceiptLeg != i || leg.Kind != FlowKind.Conversion ||
                leg.Domain != part.Domain || leg.Asset != part.Asset || leg.Name != part.Name || leg.IsCurrency != part.IsCurrency ||
                leg.IsOutflow != (part.Delta < 0) || leg.Quantity != Math.Abs(part.Delta) || !ValidQuantityProof(db, envelope, leg)) return false;
        }
        return true;
    }

    private static bool ValidQuantityProof(SqliteConnection db, CaptureEnvelope envelope, FlowLeg flow)
    {
        var source = CauseLogContracts.QuantitySource(flow.Asset, flow.Domain);
        if (!CauseLogContracts.AllowsQuantity(flow.Asset, flow.Domain, envelope.Character, source, flow.Cause)) return false;
        using var parent = SqliteRuntime.Command(db, """
            SELECT q.before_qty,q.after_qty,q.applied,o.session,o.source,o.observed,o.monotonic FROM QuantityChanges q
            JOIN Observations o ON o.commit_id=q.commit_id
            WHERE o.stable_id=$id AND q.domain=$d AND q.asset=$a
            """, ("$id", flow.QuantityObservation), ("$d", flow.Domain.ToString()), ("$a", LedgerKeys.Asset(flow.Asset)));
        using var row = parent.ExecuteReader();
        if (!row.Read() || row.IsDBNull(0) || row.GetInt32(2) != 1 || row.GetString(3) != envelope.Id.Session.ToString("N") ||
            row.GetString(4) != source ||
            row.GetInt64(5) != envelope.ObservedAt.UtcTicks || row.GetInt64(6) != envelope.MonotonicTicks) return false;
        var delta = row.GetInt64(1) - row.GetInt64(0);
        return delta != 0 && Math.Abs(delta) == flow.Quantity && (delta < 0) == flow.IsOutflow && !row.Read();
    }

    private static string ApplyDomain(SqliteConnection db, CaptureEnvelope e, DomainUpdate u, long ticket, long commit)
    {
        var domain = u.Domain.ToString();
        string? oldSession = null, oldSource = null;
        long epoch = -1, sequence = 0, blocked = -1;
        var coverage = DomainCoverage.Unverified;
        using (var command = SqliteRuntime.Command(db, "SELECT session,source,epoch,sequence,coverage,block_ticket FROM Domains WHERE domain=$d", ("$d", domain)))
        using (var reader = command.ExecuteReader())
            if (reader.Read())
            {
                oldSession = reader.GetString(0); oldSource = reader.GetString(1); epoch = reader.GetInt64(2);
                sequence = reader.GetInt64(3); coverage = (DomainCoverage)reader.GetInt32(4); blocked = reader.GetInt64(5);
            }
        var sameSession = oldSession == e.Id.Session.ToString("N");
        var decision = "applied";
        if (!u.Verified) decision = "unverified quantity evidence";
        else if (sameSession && (ticket <= blocked || u.Epoch < epoch ||
                 oldSource == e.Id.Source && e.Id.Sequence <= sequence)) decision = "late or out-of-order quantity; baseline required";
        else if (sameSession && u.Epoch == epoch && !string.IsNullOrEmpty(oldSource) && oldSource != e.Id.Source)
            decision = "quantity source changed without a new epoch";
        else if (!u.IsBaseline && (!sameSession || oldSource != e.Id.Source || epoch != u.Epoch || coverage != DomainCoverage.LastKnown))
            decision = "missing same-source/session/epoch baseline";
        else if (!u.IsBaseline)
        {
            foreach (var value in u.Values)
            {
                using var command = SqliteRuntime.Command(db, "SELECT quantity FROM Holdings WHERE domain=$d AND asset=$a", ("$d", domain), ("$a", LedgerKeys.Asset(value.Asset)));
                var old = command.ExecuteScalar();
                // An absent asset in a COMPLETE baseline is a known zero.
                var before = old is null ? 0L : (long)old;
                if (value.Before is null || value.Before != before) { decision = "before mismatch; reconciliation required"; break; }
            }
        }
        if (decision != "applied")
        {
            SqliteRuntime.Execute(db, """
                INSERT INTO Domains VALUES($d,$s,$source,$ep,$seq,$cov,$r,$c,$b)
                ON CONFLICT(domain) DO UPDATE SET coverage=$cov,reason=$r,last_commit=$c,
                sequence=CASE WHEN Domains.source=$source THEN max(Domains.sequence,$seq)
                              WHEN Domains.source='' OR $ep>Domains.epoch THEN $seq ELSE Domains.sequence END,
                source=CASE WHEN Domains.source='' OR $ep>Domains.epoch THEN $source ELSE Domains.source END,
                epoch=max(Domains.epoch,$ep)
                """, ("$d", domain), ("$s", e.Id.Session.ToString("N")), ("$source", e.Id.Source), ("$ep", u.Epoch),
                ("$cov", (int)(u.Verified ? DomainCoverage.Gap : DomainCoverage.Unverified)),
                ("$r", decision), ("$c", commit), ("$b", blocked), ("$seq", e.Id.Sequence));
            return decision;
        }
        SqliteRuntime.Execute(db, """
            INSERT INTO Domains VALUES($d,$s,$source,$ep,$seq,0,'verified last observation',$c,-1)
            ON CONFLICT(domain) DO UPDATE SET session=$s,source=$source,epoch=$ep,sequence=$seq,coverage=0,
            reason='verified last observation',last_commit=$c,block_ticket=-1
            """, ("$d", domain), ("$s", e.Id.Session.ToString("N")), ("$source", e.Id.Source), ("$ep", u.Epoch), ("$seq", e.Id.Sequence), ("$c", commit));
        if (u.IsBaseline) SqliteRuntime.Execute(db, "DELETE FROM Holdings WHERE domain=$d", ("$d", domain));
        foreach (var value in u.Values)
            SqliteRuntime.Execute(db, """
                INSERT INTO Holdings VALUES($d,$a,$i,$n,$cu,$q,$at,$c)
                ON CONFLICT(domain,asset) DO UPDATE SET name=$n,currency=$cu,quantity=$q,observed=$at,last_commit=$c
                """, ("$d", domain), ("$a", LedgerKeys.Asset(value.Asset)), ("$i", (long)value.Asset.Id),
                ("$n", value.Name), ("$cu", value.IsCurrency ? 1 : 0), ("$q", value.After), ("$at", e.ObservedAt.UtcTicks), ("$c", commit));
        // A complete dresser baseline + applied increments make absent assets known zero.
        // Keep its current ownership bounded by 800x11 even after disjoint replacements;
        // original zero changes remain in QuantityChanges/payload for history and export.
        if (e.Id.Source == CharacterDresserProjector.Source && u.Domain.Container == CharacterDresserProjector.Container)
            SqliteRuntime.Execute(db, "DELETE FROM Holdings WHERE domain=$d AND quantity=0", ("$d", domain));
        return decision;
    }

    private static long Insert(SqliteConnection db, ObservationId id, DateTimeOffset at, DateTimeOffset? occurred,
        long mono, string kind, string evidence, Confidence confidence, bool gap, int quantities, int flows, string? payload, string hash)
    {
        SqliteRuntime.Execute(db, """
            INSERT INTO Observations(stable_id,session,source,sequence,observed,occurred,monotonic,kind,evidence,confidence,has_gap,quantity_count,flow_count,payload,hash,committed)
            VALUES($id,$s,$source,$seq,$at,$occur,$mono,$kind,$e,$conf,$g,$q,$f,$p,$h,$now)
            """, ("$id", id.ToString()), ("$s", id.Session.ToString("N")), ("$source", id.Source), ("$seq", id.Sequence),
            ("$at", at.UtcTicks), ("$occur", occurred?.UtcTicks), ("$mono", mono), ("$kind", kind), ("$e", evidence),
            ("$conf", (int)confidence), ("$g", gap ? 1 : 0), ("$q", quantities), ("$f", flows), ("$p", payload), ("$h", hash), ("$now", DateTimeOffset.UtcNow.UtcTicks));
        return SqliteRuntime.Long(db, "SELECT last_insert_rowid()");
    }
}
