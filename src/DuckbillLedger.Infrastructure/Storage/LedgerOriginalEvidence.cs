using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core.Ledger;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public sealed partial class LedgerReader
{
    private readonly record struct SavedQuantity(string Domain, string Asset, long? Before, long After, bool? Applied);
    private readonly record struct SavedFlow(string Domain, string Asset, long Kind, long Quantity, long Confidence,
        bool? Verified, bool? IsCurrency, bool? IsOutflow);

    private static bool? SavedFlag(long value) => value switch { 1 => true, 0 => false, _ => null };

    private static ObservationDetail WithOriginalEvidence(SqliteConnection db, ObservationDetail detail, string? payload,
        Dictionary<long,(string Domain,string Reason)> decisions)
    {
        var item = detail.Item;
        var flows = new Dictionary<long,SavedFlow>();
        if (item.FlowCount > 0)
        {
            using var command = SqliteRuntime.Command(db, """
                SELECT ordinal,domain,asset,kind,quantity,confidence,verified,currency,outflow
                FROM Flows WHERE commit_id=$c ORDER BY ordinal
                """, ("$c",item.Commit));
            using var rows = command.ExecuteReader();
            while (rows.Read())
                flows.Add(rows.GetInt64(0), new(rows.GetString(1), rows.GetString(2), rows.GetInt64(3), rows.GetInt64(4),
                    rows.GetInt64(5), SavedFlag(rows.GetInt64(6)), SavedFlag(rows.GetInt64(7)), SavedFlag(rows.GetInt64(8))));
        }

        if (payload is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(payload);
                var root = json.RootElement;
                var original = root.Deserialize<CaptureEnvelope>(SqliteRuntime.Json);
                if (original is not null && OriginalShape(root, original, item))
                {
                    var updates = UpdateProof(db, item.Commit, original, root.GetProperty("Updates"), decisions);
                    var legs = FlowProof(original, root.GetProperty("Flows"), flows);
                    return detail with
                    {
                        Original = original, UpdateEvidence = updates, FlowEvidence = legs,
                        FlowVerified = [..legs.Select(l => l.Verified == true)]
                    };
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException or OverflowException)
            {
                // The saved record and its decisions are still available without the payload.
            }
        }
        return detail with
        {
            FlowVerified = [..flows.Values.Select(f => f.Verified == true)],
            UnreadableOriginal = payload is not null || item.QuantityCount > 0 || item.FlowCount > 0 || item.Kind == "Baseline"
        };
    }

    private static bool OriginalShape(JsonElement root, CaptureEnvelope original, HistoryItem item)
    {
        // Missing required numbers would otherwise become zero on deserialization.
        if (original.Id != item.Id || original.ObservedAt != item.ObservedAt || original.Updates.IsDefault || original.Flows.IsDefault ||
            original.Flows.Length != item.FlowCount || !root.TryGetProperty("Updates",out var updates) ||
            !root.TryGetProperty("Flows",out var flows) || updates.ValueKind != JsonValueKind.Array ||
            flows.ValueKind != JsonValueKind.Array || updates.GetArrayLength() != original.Updates.Length ||
            flows.GetArrayLength() != original.Flows.Length) return false;
        var index = 0;
        var count = 0;
        foreach (var update in updates.EnumerateArray())
        {
            var stored = original.Updates[index++];
            if (stored is null || !stored.Domain.IsValid || stored.Values.IsDefault || update.ValueKind != JsonValueKind.Object ||
                !update.TryGetProperty("Values",out var values) || values.ValueKind != JsonValueKind.Array ||
                values.GetArrayLength() != stored.Values.Length) return false;
            var offset = 0;
            foreach (var value in values.EnumerateArray())
            {
                var balance = stored.Values[offset++];
                if (value.ValueKind != JsonValueKind.Object || balance is null || !balance.Asset.IsValid || balance.Name is null || balance.Before < 0 || balance.After < 0 ||
                    !value.TryGetProperty("After",out var after) || after.ValueKind != JsonValueKind.Number) return false;
                count++;
            }
        }
        index = 0;
        foreach (var flow in flows.EnumerateArray())
        {
            var leg = original.Flows[index++];
            if (flow.ValueKind != JsonValueKind.Object || leg is null || !leg.Domain.IsValid || !leg.Asset.IsValid || leg.Quantity <= 0 || leg.Name is null ||
                !Enum.IsDefined(leg.Kind) || !Enum.IsDefined(leg.Confidence) || !flow.TryGetProperty("Kind",out _) ||
                !flow.TryGetProperty("Confidence",out _)) return false;
        }
        return count == item.QuantityCount;
    }

    private static ImmutableArray<OriginalUpdateEvidence> UpdateProof(SqliteConnection db, long commit,
        CaptureEnvelope original, JsonElement updates, Dictionary<long,(string Domain,string Reason)> decisions)
    {
        if (original.Updates.IsEmpty) return [];
        var saved = new Dictionary<long,SavedQuantity>();
        using (var command = SqliteRuntime.Command(db, """
            SELECT ordinal,domain,asset,before_qty,after_qty,applied
            FROM QuantityChanges WHERE commit_id=$c ORDER BY ordinal
            """, ("$c",commit)))
        using (var rows = command.ExecuteReader())
        {
            while (rows.Read())
                saved.Add(rows.GetInt64(0), new(rows.GetString(1),rows.GetString(2),
                    rows.IsDBNull(3) ? null : rows.GetInt64(3),rows.GetInt64(4),SavedFlag(rows.GetInt64(5))));
        }
        var result = ImmutableArray.CreateBuilder<OriginalUpdateEvidence>(original.Updates.Length);
        long ordinal = 0;
        foreach (var element in updates.EnumerateArray())
        {
            var update = original.Updates[result.Count];
            var domain = update.Domain.ToString();
            bool? applied = decisions.TryGetValue(ordinal,out var decision) && decision.Domain == domain &&
                !string.IsNullOrWhiteSpace(decision.Reason) ? decision.Reason == "applied" : null;
            var values = ImmutableArray.CreateBuilder<OriginalValueEvidence>(update.Values.Length);
            foreach (var row in element.GetProperty("Values").EnumerateArray())
            {
                var value = update.Values[values.Count];
                var matched = saved.TryGetValue(ordinal++,out var quantity) && quantity.Domain == domain &&
                    quantity.Asset == LedgerKeys.Asset(value.Asset) && quantity.Before == value.Before &&
                    quantity.After == value.After && quantity.Applied == applied;
                values.Add(new(BalanceFlag(row,"IsCurrency"),matched ? applied : null));
            }
            // Empty snapshots still consume one decision ordinal on the writer.
            if (update.Values.IsEmpty) ordinal++;
            result.Add(new(BalanceFlag(element,"IsBaseline"),BalanceFlag(element,"Verified"),applied,values.MoveToImmutable()));
        }
        return result.MoveToImmutable();
    }

    private static ImmutableArray<OriginalFlowEvidence> FlowProof(CaptureEnvelope original,
        JsonElement flows, Dictionary<long,SavedFlow> saved)
    {
        var result = ImmutableArray.CreateBuilder<OriginalFlowEvidence>(original.Flows.Length);
        foreach (var element in flows.EnumerateArray())
        {
            var leg = original.Flows[result.Count];
            var currency = BalanceFlag(element,"IsCurrency");
            var outward = BalanceFlag(element,"IsOutflow");
            var matched = saved.TryGetValue(result.Count,out var row) && row.Domain == leg.Domain.ToString() &&
                row.Asset == LedgerKeys.Asset(leg.Asset) && row.Kind == (int)leg.Kind && row.Quantity == leg.Quantity &&
                row.Confidence == (int)leg.Confidence && (currency is null || currency == row.IsCurrency) &&
                (outward is null || outward == row.IsOutflow);
            result.Add(new(currency,BalanceFlag(element,"QuantityVerified"),outward,matched ? row.Verified : null));
        }
        return result.MoveToImmutable();
    }
}
