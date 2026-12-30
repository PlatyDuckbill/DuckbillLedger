using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class TransformationBatchScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9849);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(1)));
    private static LedgerDomain Domain(int container = 0) => new("character", Character.ContentId, container);
    private static readonly AssetKey Input = new(AssetNamespace.Item, 9901), Result = new(AssetNamespace.Item, 9902), Crystal = new(AssetNamespace.Item, 4);
    private static CharacterCauseMatcher Matcher(LedgerSession s) { var m = new CharacterCauseMatcher(1000); m.Begin(s); return m; }
    private static CaptureEnvelope Quantity(LedgerSession s) => new(Character, new(s.Id, CharacterInventoryProjector.Source, 2), At, 1000, "offline", "independent transformation evidence",
        [new(Domain(), 1, false, true, [new(Input, "input", false, 1, 0), new(Result, "result", false, 0, 1)]),
         new(Domain(2001), 1, false, true, [new(Crystal, "crystal", true, 10, 13)])], []);
    private static CauseLog[] Logs(LedgerSession s) =>
    [
        new(new(s.Id, CauseLogContracts.LogSource, 1), Guid.NewGuid(), 4321, CauseActor.Local, Input, 1, 0, At, 1100),
        new(new(s.Id, CauseLogContracts.LogSource, 2), Guid.NewGuid(), 4322, CauseActor.Unknown, Result, 1, 0, At, 1110),
        new(new(s.Id, CauseLogContracts.LogSource, 3), Guid.NewGuid(), 4323, CauseActor.Unknown, Crystal, 3, 0, At, 1120),
    ];
    private static void Add(CharacterCauseMatcher m, CaptureEnvelope q, IEnumerable<CauseLog> logs)
    { if (!m.AddQuantity(q) || logs.Any(log => !m.AddLog(log))) throw new InvalidOperationException("Transformation batch setup."); }
    private static CaptureEnvelope Raw(CauseLog log) => new(Character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), Character); var q = Quantity(s); var logs = Logs(s);
        var m = Matcher(s); Add(m, q, logs);
        check(m.Advance(2999).IsEmpty, "Disjoint transformation evidence settled early.");
        var matches = m.Advance(3000);
        check(matches.Length == 3 && matches.SelectMany(e => e.Flows).All(f => f.Kind == FlowKind.Conversion && f.Confidence == Confidence.Estimated) &&
            matches.Select(e => e.Flows[0].ReceiptId).Distinct().Count() == 3 && m.Status.Matched == 3 && m.Status.Ambiguous == 0 && m.Status.Logs == 0,
            "Distinct input/result notifications in one quantity observation were lost or merged into one receipt.");
        check(matches.All(e => e.ContractVersion == "quantity-log-match/v1" && e.Flows.All(f => f.QuantityObservation == q.Id.ToString())) &&
            matches.Where(e => !e.Flows[0].IsOutflow).All(e => e.Evidence.Contains("complete reward receipt unknown", StringComparison.Ordinal)),
            "Independent numeric notifications inferred complete rewards/input association.");
        m = Matcher(s); Add(m, q, logs.Reverse());
        check(m.Advance(3000).SelectMany(e => e.Flows).Select(f => f.Asset).ToHashSet().SetEquals([Input, Result, Crystal]), "Batch depended on callback order.");
        var collectable = new AssetKey(AssetNamespace.Item, Input.Id, isCollectable: true, collectability: 600);
        var reductionQ = q with { Updates = q.Updates.Select(u => u with { Values = u.Values.Select(v => v.Asset == Input ? v with { Asset = collectable } : v).ToImmutableArray() }).ToImmutableArray() };
        var reduction = logs.Select(l => l with { LogId = l.LogId switch { 4321 => 3553, 4322 => 3554, _ => 3555 }, Asset = l.Asset == Input ? collectable : l.Asset }).ToArray();
        m = Matcher(s); Add(m, reductionQ, reduction);
        check(m.Advance(3000).Length == 3, "Collectability-specific reduction input blocked distinct result notifications.");
        m = Matcher(s); Add(m, q, logs.Skip(1));
        check(m.Advance(3000).Length == 2, "Result-only batch required an invented input receipt.");
        foreach (var (label, evidence) in new (string, CauseLog[])[]
        {
            ("duplicate result", [.. logs, logs[1] with { Id = logs[1].Id with { Sequence = 4 }, Receipt = Guid.NewGuid() }]),
            ("generic obtain competitor", [.. logs, logs[1] with { Id = logs[1].Id with { Sequence = 4 }, Receipt = Guid.NewGuid(), LogId = 750, Actor = CauseActor.Local }]),
            ("mixed craft result", [logs[0], logs[1] with { LogId = 1158 }, logs[2]]),
        })
        {
            m = Matcher(s); Add(m, q, evidence);
            check(m.Advance(3000).IsEmpty && m.Status.Ambiguous == 1, "Batch bypassed overlapping/non-transformation evidence: " + label);
        }
        m = Matcher(s); Add(m, q, logs);
        var younger = q with { Id = q.Id with { Sequence = 3 }, MonotonicTicks = 1500 };
        if (!m.AddQuantity(younger)) throw new InvalidOperationException("Younger quantity setup.");
        check(m.Advance(3000).IsEmpty && m.Advance(4000).IsEmpty && m.Status.Ambiguous == 2, "Batch reused a log matching another younger quantity.");
        m = Matcher(s); Add(m, q, logs); m.Invalidate();
        check(m.Advance(3000).IsEmpty && m.Status.Dropped == 4, "Batch crossed a capture gap.");
        m = Matcher(s); Add(m, q, logs); m.Begin(new(Guid.NewGuid(), Character));
        check(m.Advance(3000).IsEmpty && !m.AddQuantity(q) && !m.AddLog(logs[0]), "Batch crossed a session.");
        m = Matcher(s); Add(m, q, logs); m.Advance(3000); m.AddQuantity(younger);
        check(m.Advance(4000).IsEmpty && m.Status.Unmatched == 1, "Selected batch logs were reused.");
        await PersistAsync(root, s, q, logs, matches, check);
        Console.WriteLine("Independent transformation notifications in one frame, strict disjoint assets, competing graph/gaps/sessions and persisted receipts passed.");
    }

    private static async Task PersistAsync(string root, LedgerSession s, CaptureEnvelope q, CauseLog[] logs, ImmutableArray<CaptureEnvelope> matches, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "transformation-batches");
        await using var writer = await LedgerWorkspace.OpenAsync(Path.Combine(folder, "ledger.db"), s, LedgerPurpose.Offline);
        var reader = new LedgerReader(writer.DatabasePath, Character, LedgerPurpose.Offline);
        var baseline = q with { Id = q.Id with { Sequence = 1 }, ObservedAt = At.AddSeconds(-1), MonotonicTicks = 0,
            Updates = q.Updates.Select(u => u with { IsBaseline = true, Values = u.Values.Select(v => v with { Before = null, After = v.Before!.Value }).ToImmutableArray() }).ToImmutableArray() };
        foreach (var e in new[] { baseline, q }.Concat(logs.Select(Raw)).Concat(matches))
            if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Batch persistence setup.");
        await writer.FlushAsync();
        var history = await reader.HistoryAsync(Filter);
        foreach (var e in matches)
            check((await reader.DetailAsync(history.Items.Single(row => row.Id == e.Id).Commit)).FlowVerified.All(v => v), "Independent batch proof rejected a disjoint quantity leg.");
        var stats = await reader.StatisticsAsync(Filter, StatisticsPeriod.Day, TimeZoneInfo.Utc);
        check(stats.Rows.Sum(row => row.Estimated.ConversionIn) == 4 && stats.Rows.Sum(row => row.Estimated.ConversionOut) == 1 &&
            (await reader.DashboardAsync(Filter)).Totals.IsEmpty, "Batch duplicated units or promoted confirmed totals.");
        var activities = await reader.ActivitiesAsync(Filter);
        var rootRow = activities.Items.Single(row => row.RootCommit == history.Items.Single(r => r.Id == q.Id).Commit);
        var activity = await reader.ActivityDetailAsync(rootRow.RootCommit,
            activities.Fence, activities.Dataset, activities.Revision);
        check(activity.Records.Length == 7 && rootRow.Cause == FlowCause.Unspecified && rootRow.FlowKind == FlowKind.Conversion && rootRow.HasAdditionalChanges,
            "Grouped view dropped independent proofs or labeled all changes with only the latest result's cause.");
        var connected = await reader.DetailAsync(rootRow.RootCommit);
        check(connected.SavedCauses.Length == 3 && connected.SavedCauses.All(link => link.Logs.Length == 1 &&
            link.Quantity.Item.Id == q.Id) && connected.SavedCauses.SelectMany(link => link.Logs).Select(l => l.Item.Id)
                .ToHashSet().SetEquals(logs.Select(l => l.Id)), "One quantity lost independent saved evidence.");
        check(activity.Records.All(row => row.SavedCauses.Length == (row.Item.Id == q.Id ? 3 : 1)),
            "Activity attributed every transformation to every log.");
        foreach (var record in history.Items.Where(row => row.Id.Source == CauseLogContracts.LogSource))
        {
            var proof = (await reader.DetailAsync(record.Commit)).SavedCauses.Single();
            check(proof.Logs.Single().Item.Id == record.Id && proof.Classification.Original!.Flows.All(leg =>
                leg.CauseObservation == record.Id.ToString()), "Reverse log lookup mixed independent saved evidence.");
        }
        var exported = Path.Combine(folder, "results.csv");
        check(await LedgerDataManagement.ExportCsvAsync(reader, Filter, exported) > 0 && File.ReadAllText(exported).Contains("DesynthesisResult", StringComparison.Ordinal), "Batch evidence lost CSV access.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline)).LastCommit == writer.Status.LastCommit,
            "Independent batch receipts did not survive a consistent backup.");
    }
}
