using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    // Only explicit detail requests enrich records. CSV, nearby-log reads and page queries
    // still use the flat original. Match the maximum size of one activity detail.
    private const int MaximumLinkedRecords = 128;

    private ObservationDetail DisplayOriginal(SqliteConnection db, ObservationDetail anchor, long fence, CancellationToken token)
    {
        if (!anchor.OriginalIdentityMatches || anchor.Original is not { } original || original.Character != Character)
            return anchor;
        var item = anchor.Item;
        var classification = item.Id.Source == CauseLogContracts.FlowSource;
        var log = item.Id.Source == CauseLogContracts.LogSource;
        if (!classification && !log && (!IsQuantitySource(item.Id.Source) ||
            !original.Updates.Any(u => !u.IsBaseline && !u.Values.IsEmpty))) return anchor;

        var records = new List<ObservationDetail> { anchor };
        var limited = false;
        if (!classification)
        {
            foreach (var commit in ReferencingCauses(db, item, fence, log).ToArray())
            {
                token.ThrowIfCancellationRequested();
                if (records.Count >= MaximumLinkedRecords) { limited = true; break; }
                records.Add(Detail(db, commit, fence));
            }
        }
        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in records)
        {
            if (!IsSavedClassification(row)) continue;
            var flows = row.Original!.Flows;
            if (flows[0].QuantityObservation is not { } parent) continue;
            references.Add(parent);
            foreach (var leg in flows.Take(MoneyBonusSet.MaximumLogs))
                if (leg.CauseObservation is { } id) references.Add(id);
        }
        references.Remove(item.Id.ToString());
        if (references.Count != 0)
        {
            // No recursive DetailAsync calls. All related originals use this read transaction,
            // session, annotations fence and stable identity, even on older unindexed ledgers.
            using var command = SqliteRuntime.Command(db, SavedOriginalsSql, ("$ids",JsonSerializer.Serialize(references)), ("$session",item.Id.Session.ToString("N")), ("$fence",fence));
            var commits = new List<long>();
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                {
                    if (records.Count + commits.Count >= MaximumLinkedRecords) { limited = true; break; }
                    commits.Add(rows.GetInt64(0));
                }
            foreach (var commit in commits)
            {
                token.ThrowIfCancellationRequested();
                records.Add(Detail(db, commit, fence));
            }
        }
        var result = DisplayGroup([..records])[0];
        return limited ? result with { SavedCausesLimited = true } : result;
    }

    internal const string SavedOriginalsSql = """
        SELECT o.commit_id FROM json_each($ids) key CROSS JOIN Observations o
        WHERE o.stable_id=key.value
        AND session=$session AND commit_id<=$fence
        AND o.source IN ('character-current-view/v1','character-keyitems-view/v1',
            'character-armoury-view/v1','character-currency-view/v1','character-cause/log/v1')
        ORDER BY commit_id
        """;

    internal static string SavedReferenceQuery(SqliteConnection db, bool log)
    {
        // Every regular receipt shares one log across all legs. The notification-set contract has
        // at most four distinct logs. Resolve each position independently so SQLite can
        // seek each expression index instead of scanning a whole session per record.
        var indexed = HasActivityIndexes(db, log);
        string Query(string index, params string[] fields)
        {
            var hint = indexed ? " INDEXED BY " + index : "";
            var matches = string.Join(" OR ", fields.Select(field => $"json_extract(d.payload,'$.Flows{field}')=$id"));
            if (!indexed) matches = $"CASE WHEN json_valid(d.payload) THEN ({matches}) ELSE 0 END";
            return $"""
                SELECT d.commit_id FROM Observations d{hint}
                WHERE d.source='character-causes/v1' AND d.session=$session AND d.has_gap=0
                AND d.commit_id>$anchor AND d.commit_id<=$fence AND d.flow_count>0
                AND ({matches})
                AND NOT EXISTS(SELECT 1 FROM Flows f WHERE f.commit_id=d.commit_id AND f.verified<>1)
                """;
        }
        var search = !log ? Query("ix_cause_parent","[0].QuantityObservation") :
            indexed ? string.Join(" UNION ", Query("ix_cause_log","[0].CauseObservation"),
                Query("ix_cause_log1","[1].CauseObservation"),Query("ix_cause_log2","[2].CauseObservation"),
                Query("ix_cause_log3","[3].CauseObservation")) :
            Query("","[0].CauseObservation","[1].CauseObservation","[2].CauseObservation","[3].CauseObservation");
        return search + " ORDER BY 1 LIMIT $limit";
    }

    private static IEnumerable<long> ReferencingCauses(SqliteConnection db, HistoryItem item, long fence, bool log)
    {
        using var command = SqliteRuntime.Command(db, SavedReferenceQuery(db, log),
            ("$id", item.Id.ToString()), ("$anchor",item.Commit), ("$session",item.Id.Session.ToString("N")),
            ("$fence",fence), ("$limit",MaximumLinkedRecords));
        using var rows = command.ExecuteReader();
        while (rows.Read()) yield return rows.GetInt64(0);
    }

    private static bool IsQuantitySource(string source) => source is CharacterInventoryProjector.Source
        or CharacterArmouryProjector.Source or CharacterKeyItemsProjector.Source or CharacterCurrencyProjector.Source;

    private bool IsSavedClassification(ObservationDetail row) => row.OriginalIdentityMatches &&
        !row.Item.HasGap && row.Item.Id.Source == CauseLogContracts.FlowSource && row.Original is { } e &&
        e.Character == Character && e.IsValid && !e.Flows.IsEmpty && e.Updates.IsEmpty && e.Equipment is null &&
        row.FlowEvidence.Length == e.Flows.Length && row.FlowEvidence.All(p => p.Verified == true && p.Assertion == true);

    private ObservationDetail ReadRecordedLog(ObservationDetail row)
    {
        if (row.OriginalIdentityMatches && row.Original?.Character == Character && row.Item.Id.Source == CauseLogContracts.LogSource &&
            ReadEvidence.Read(row.Original) is { } move) return row with { RecordedEvidence = move };
        if (row.Item.Id.Source != CauseLogContracts.LogSource || !row.OriginalIdentityMatches ||
            row.Original is not { ContractVersion: "cause-log/v1" } original || original.Character != Character ||
            !original.Updates.IsEmpty || !original.Flows.IsEmpty || original.Equipment is not null) return row;
        try
        {
            var log = JsonSerializer.Deserialize<CauseLog>(original.Evidence,SqliteRuntime.Json);
            if (log is not null && log.Id == original.Id && log.ObservedAt == original.ObservedAt &&
                log.MonotonicTicks == original.MonotonicTicks && CauseLogContracts.Expected.ContainsKey(log.LogId) &&
                CauseLogContracts.IsValid(log)) return row with { RecordedCauseLog = log };
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException or OverflowException) { }
        return row;
    }

    private ImmutableArray<ObservationDetail> DisplayGroup(ImmutableArray<ObservationDetail> records)
    {
        var originals = records.Select(ReadRecordedLog).ToArray();
        var index = new Dictionary<string,ObservationDetail>(StringComparer.Ordinal);
        foreach (var row in originals)
            if (row.OriginalIdentityMatches && row.Original?.Character == Character)
                index.TryAdd(row.Item.Id.ToString(),row);

        var memberships = new Dictionary<long,List<OriginalCauseEvidence>>();
        foreach (var row in originals)
        {
            if (!IsSavedClassification(row) || ResolveSavedCause(row,index) is not { } proof) continue;
            void Add(ObservationDetail member)
            {
                if (!memberships.TryGetValue(member.Item.Commit, out var entries))
                    memberships[member.Item.Commit] = entries = [];
                entries.Add(proof);
            }
            Add(proof.Quantity);
            Add(proof.Classification);
            foreach (var log in proof.Logs) Add(log);
        }
        // References inside the proof point at the flat originals. There is no navigable
        // cycle, and an activity with several classifications keeps one quantity payload.
        return [..originals.Select(row => memberships.TryGetValue(row.Item.Commit,out var links)
            ? row with { SavedCauses = [..links.OrderBy(link => link.Classification.Item.Commit)] } : row)];
    }

    private static OriginalCauseEvidence? ResolveSavedCause(ObservationDetail classification,
        Dictionary<string,ObservationDetail> index)
    {
        var e = classification.Original!;
        var parent = e.Flows[0].QuantityObservation;
        if (parent is null || !index.TryGetValue(parent,out var quantity) || quantity.Original is not { } q ||
            !IsQuantitySource(q.Id.Source) || q.Id.Session != e.Id.Session || quantity.Item.Commit >= classification.Item.Commit ||
            q.ObservedAt != e.ObservedAt || q.MonotonicTicks != e.MonotonicTicks || !q.IsValid) return null;
        var logs = new Dictionary<string,ObservationDetail>(StringComparer.Ordinal);
        var amounts = new Dictionary<(LedgerDomain Domain, AssetKey Asset, bool Currency),decimal>();
        if (ReadEvidence.IsClassification(e.ContractVersion))
        {
            if (e.Flows[0].CauseObservation is not { } source || !index.TryGetValue(source,out var saved) || saved.RecordedEvidence is not { } move || move.Classification != e.ContractVersion ||
                saved.Item.Commit >= classification.Item.Commit || !move.Matches(q) || !move.Build(q,e.Id).Flows.SequenceEqual(e.Flows)) return null;
            foreach (var leg in e.Flows) amounts.Add((leg.Domain,leg.Asset,leg.IsCurrency), leg.IsOutflow ? -leg.Quantity : leg.Quantity);
            return Applied(quantity,q,amounts) ? new(quantity,classification,[saved]) : null;
        }
        for (var i = 0; i < e.Flows.Length; i++)
        {
            var leg = e.Flows[i];
            var proof = classification.FlowEvidence[i];
            if (leg.QuantityObservation != parent || leg.CauseObservation is not { } id ||
                !index.TryGetValue(id,out var evidence) || evidence.RecordedCauseLog is not { } log ||
                evidence.Item.Commit >= classification.Item.Commit || log.Id.Session != e.Id.Session || log.Receipt != leg.ReceiptId ||
                leg.Cause == FlowCause.Unspecified || proof.IsCurrency != leg.IsCurrency || proof.IsOutflow != leg.IsOutflow ||
                !CauseLogContracts.AllowsQuantity(leg.Asset,leg.Domain,e.Character,q.Id.Source,leg.Cause)) return null;
            var expected = CauseLogContracts.Cause(log);
            if (leg.Cause != expected && !(e.ContractVersion == CraftRecipeMatch.Version &&
                leg.Cause == FlowCause.Crafting && expected == FlowCause.CraftResult)) return null;
            if (MoneyBonusSet.IsSet(e.ContractVersion) && leg.Quantity != log.Quantity) return null;
            logs.TryAdd(id,evidence);
            var key = (leg.Domain,leg.Asset,leg.IsCurrency);
            amounts[key] = amounts.GetValueOrDefault(key) + (leg.IsOutflow ? -leg.Quantity : leg.Quantity);
        }
        if (MoneyBonusSet.IsSet(e.ContractVersion))
        {
            if (logs.Count != e.Flows.Length || !MoneyBonusSet.Matches(q,logs.Values.Select(r => r.RecordedCauseLog!).ToArray()))
                return null;
        }
        else
        {
            if (logs.Count != 1) return null;
            var original = logs.Values.Single().RecordedCauseLog!;
            if (e.ContractVersion == CraftRecipeMatch.Version
                ? !CraftRecipeMatch.TryMatch(q,original,out var parts) || parts.Length != e.Flows.Length
                : !CauseQuantityMatch.Matches(q,original)) return null;
        }

        return Applied(quantity,q,amounts) ? new(quantity,classification,[..logs.Values.OrderBy(o => o.Item.Commit)]) : null;
    }

    private static bool Applied(ObservationDetail quantity, CaptureEnvelope q, Dictionary<(LedgerDomain Domain, AssetKey Asset, bool Currency),decimal> amounts)
    {
        // Use the accepted typed changes, never a baseline, an absent direction or the
        // claimed amount alone. A set of Local bonuses consumes one shared gil delta.
        for (var i = 0; i < q.Updates.Length; i++)
        {
            var update = q.Updates[i];
            var decision = quantity.UpdateEvidence[i];
            for (var j = 0; j < update.Values.Length; j++)
            {
                var value = update.Values[j];
                if (!amounts.Remove((update.Domain,value.Asset,value.IsCurrency),out var amount)) continue;
                var saved = decision.Values[j];
                if (saved.Applied != true || saved.IsCurrency != value.IsCurrency ||
                    decision.IsBaseline != false || decision.Assertion != true || value.Before is not { } before ||
                    amount == 0 || amount != (decimal)value.After - before) return false;
            }
        }
        return amounts.Count == 0;
    }
}
