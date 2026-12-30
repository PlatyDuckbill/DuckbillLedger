using System.Globalization;
using System.Text;
using System.Diagnostics;

namespace DuckbillLedger.Core.Diagnostics;

public static class ProbeReport
{
    public const string Schema = "duckbill-ledger-m0/v3";

    /// <summary>Formats copied managed samples only; never receives names, addresses or persistent owner IDs.</summary>
    public static string Create(ProbeSnapshot snapshot)
    {
        var output = new StringBuilder(8_192);
        output.AppendLine(Schema);
        var baselineState = snapshot.Baseline.FrameInterval.Values.Length == 0 ? "unmeasured" : snapshot.BaselineClean.ToString();
        output.AppendLine(FormattableString.Invariant($"Mode={snapshot.Mode}; Fault={snapshot.Fault}; InventoryServiceResolved={snapshot.InventoryServiceResolved}; BaselineClean={baselineState}; LastObservedCharacterLoaded={snapshot.CharacterLoaded}; Epoch={snapshot.Epoch}; MonoFrequency={Stopwatch.Frequency}"));
        output.AppendLine("Scope=diagnostic-only; OwnerAttribution=unverified; DurableHistory=false; OtherInventorySubscribers=unknown");
        output.AppendLine("FrameInterval=whole-framework-interval-not-inventory-service-duration; Callback=own-handler-only; OwnFrame=sum-between-own-framework-ticks; Unit=ms; Percentiles=rolling-2048-samples");
        Metrics(output, "Baseline", snapshot.Baseline);
        Metrics(output, "Observation", snapshot.Observation);
        output.AppendLine(FormattableString.Invariant($"Batches={snapshot.InventoryBatches}; Changes={snapshot.InventoryChanges}; MetadataOnly={snapshot.MetadataOnly}; Ignored={snapshot.IgnoredChanges}; Invalid={snapshot.InvalidValues}; Lost={snapshot.LostSamples}; WrongThread={snapshot.WrongThread}; BudgetExceeded={snapshot.BudgetExceeded}; TruncatedParameters={snapshot.TruncatedParameters}; RingOverwritten={snapshot.Overwritten}"));
        output.AppendLine("RingOverwritten=bounded-retention; Lost=skipped-callback/frame-units-plus-unvisited-raw-entries; not-ledger-loss-count");
        if (snapshot.Guard is { } guard)
            output.AppendLine(FormattableString.Invariant($"RetainerGuard=candidate-staging-only; ReceiptAdapter=unavailable; Domains={guard.Domains}; PendingDomains={guard.PendingDomains}; VerifiedDomains={guard.VerifiedDomains}; Suppressed={guard.SuppressedChanges}; BeforeMismatches={guard.BeforeMismatches}; ObservedChanges={guard.ObservedChanges}"));
        output.AppendLine("Inventory<=32: protect first4/last-character12/last-retainer-added8/last-retainer-other8 then fill; RecentLog<=16; RetainerContext<=4; ContainerContext<=6; SessionContext<=2");
        output.AppendLine("IntegerMask bit n means Pn was copied; unknown parameters are not zero evidence; Batch=SDK-diff-batch-not-transaction; retainer Added is not confirmed acquisition");
        foreach (var cost in (snapshot.WorstCosts ?? []).OrderByDescending(c => c.Milliseconds).ThenBy(c => c.Ordinal).Take(8))
            output.AppendLine(FormattableString.Invariant($"Peak Scope={cost.Kind} Phase={cost.Phase} Ordinal={cost.Ordinal} At={cost.ObservedAt:O} Mono={cost.MonotonicTicks} E={cost.Epoch} Ms={cost.Milliseconds:F4} AllocatedBytes={cost.AllocatedBytes?.ToString(CultureInfo.InvariantCulture) ?? "unmeasured"} Batch={cost.Batch} Input={cost.Input} Visited={cost.Visited} Captured={cost.Captured} RetainerAdded={cost.RetainerAdded} Log={cost.LogId}"));
        var allowed = SelectInventory(snapshot.Records)
            .Concat(snapshot.Records.Where(r => r.Kind == ProbeRecordKind.Log).TakeLast(16))
            .Concat(snapshot.Records.Where(r => r.Kind == ProbeRecordKind.RetainerCandidate).TakeLast(4))
            .Concat(snapshot.Records.Where(r => r.Kind == ProbeRecordKind.ContainerState).TakeLast(6))
            .Concat(snapshot.Records.Where(r => r.Kind == ProbeRecordKind.Session).TakeLast(2))
            .OrderBy(r => r.Sequence);
        foreach (var record in allowed)
        {
            output.Append(record.Sequence.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(record.ObservedAt.ToString("O", CultureInfo.InvariantCulture))
                .Append(FormattableString.Invariant($" E={record.Epoch} {record.Kind} Mono={record.MonotonicTicks} C={record.Container} Slot={record.Slot} State={record.Readiness} Slots={record.ContainerSlots} R~={record.CandidateAlias}"));
            if (record.Kind == ProbeRecordKind.Inventory)
            {
                output.Append(FormattableString.Invariant($" Raw={record.InventoryKind} Area={record.Area} Batch={record.Batch}"));
                if (record.Area == ProbeArea.RetainerContainers)
                    output.Append(FormattableString.Invariant($" RetainerAvailable={record.RetainerAvailable} RetainerReady={record.RetainerReady}"));
                Item(output, " Before", record.Before);
                Item(output, " After", record.After);
                output.Append(" Wallet=").Append(record.Wallet.State);
                if (record.Wallet.State == ProbeWalletState.Present)
                    output.Append('/').Append(record.Wallet.Count.ToString(CultureInfo.InvariantCulture));
                output.Append(" Via=").Append(record.Wallet.Source);
                output.Append(" Guard=").Append(record.Guard?.ToString() ?? "not-evaluated");
            }
            else if (record.Kind == ProbeRecordKind.Log)
            {
                var p = record.Parameters;
                output.Append(FormattableString.Invariant($" Log={record.LogId} Params={record.ParameterCount} IntMask={p.IntegerMask:X2} P=[{p.P0},{p.P1},{p.P2},{p.P3},{p.P4},{p.P5}] Source={record.SourceActor} Target={record.TargetActor}"));
            }
            else if (record.Kind == ProbeRecordKind.RetainerCandidate)
                output.Append(FormattableString.Invariant($" Available={record.RetainerAvailable} Ready={record.RetainerReady} CandidateGil={record.CandidateGil?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"));
            output.AppendLine();
        }
        return output.ToString();
    }

    private static void Item(StringBuilder output, string label, ProbeItem value) =>
        output.Append(FormattableString.Invariant($"{label}={value.ItemId}x{value.Quantity}/HQ={value.Hq}/Collect={value.Collectable}/{value.Collectability}"));

    private static void Metrics(StringBuilder output, string label, ProbeMetrics metrics)
    {
        Series(output, label + ".Frame", metrics.FrameInterval.Statistics());
        Series(output, label + ".OwnTick", metrics.OwnTick.Statistics());
        Series(output, label + ".OwnFrame", metrics.OwnFrame.Statistics());
        Series(output, label + ".OwnCallback", metrics.OwnCallback.Statistics());
        output.AppendLine(FormattableString.Invariant($"{label}.CallbackCount={metrics.CallbackCount}; OwnCallbackAllocatedBytes={metrics.CallbackAllocatedBytes}"));
        if (metrics.TotalFrames != 0)
            output.AppendLine(FormattableString.Invariant($"{label}.OwnFrame.RunFrames={metrics.TotalFrames}; RunMax={metrics.RunMaxOwnFrame:F4}; rolling-frame/callback windows may cover different periods"));
    }

    private static IEnumerable<ProbeRecord> SelectInventory(ProbeRecord[] records)
    {
        var inventory = records.Where(r => r.Kind == ProbeRecordKind.Inventory).ToArray();
        var priority = inventory.Take(4)
            .Concat(inventory.Where(r => r.Area == ProbeArea.CharacterContainers).TakeLast(12))
            .Concat(inventory.Where(r => r.Area == ProbeArea.RetainerContainers && r.InventoryKind == ProbeInventoryKind.Added).TakeLast(8))
            .Concat(inventory.Where(r => r.Area == ProbeArea.RetainerContainers && r.InventoryKind != ProbeInventoryKind.Added).TakeLast(8))
            .Concat(inventory.Reverse());
        var seen = new HashSet<long>();
        var selected = new List<ProbeRecord>(32);
        foreach (var record in priority)
        {
            if (!seen.Add(record.Sequence)) continue;
            selected.Add(record);
            if (selected.Count == 32) break;
        }
        return selected;
    }

    private static void Series(StringBuilder output, string label, ProbeStatistics statistics)
    {
        if (statistics.Count == 0) output.AppendLine(label + ": N=0; State=unmeasured");
        else output.AppendLine(FormattableString.Invariant($"{label}: N={statistics.Count}; Mean={statistics.Mean:F4}; P95={statistics.P95:F4}; P99={statistics.P99:F4}; Max={statistics.Max:F4}"));
    }
}
