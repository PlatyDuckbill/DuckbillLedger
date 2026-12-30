using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class DresserScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9895);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static LedgerDomain Domain => new("character", Character.ContentId, CharacterDresserProjector.Container);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(1)), Domain: Domain.ToString());
    private static readonly ImmutableArray<bool> Partial = Enumerable.Range(0, 11).Select(i => i is 2 or 5).ToImmutableArray();
    private static ImmutableArray<DresserSlotCopy> EmptySlots() => Enumerable.Range(0, 800).Select(i => new DresserSlotCopy(i, null)).ToImmutableArray();
    private static CharacterDresserProjector Projector(LedgerSession session) { var p = new CharacterDresserProjector(); p.Begin(session); return p; }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var parts = ImmutableArray.Create<uint>(0, 0, 42, 43, 0, 44, 0, 0, 0, 0, 0);
        var sets = ImmutableDictionary<uint, ImmutableArray<uint>>.Empty.Add(9000, parts);
        var gear = ImmutableHashSet.Create<uint>(42, 43, 44);
        var contract = new DresserReadbackContract(gear, sets);
        check(contract.IsValid && !new DresserReadbackContract(gear.Add(9000), sets).IsValid &&
            !new DresserReadbackContract(gear.Remove(44), sets).IsValid &&
            !new DresserReadbackContract(gear, sets.SetItem(9000, parts.SetItem(3, 42))).IsValid,
            "Dresser catalog accepted set/item ambiguity, missing gear or repeated piece columns.");
        var slots = EmptySlots();
        var empty = DresserReadbackAdmission.Accept(contract, slots);
        check(!empty.IsDefault && empty.IsEmpty && DresserReadbackAdmission.Accept(contract, default).IsDefault &&
            DresserReadbackAdmission.Accept(contract, slots.RemoveAt(0)).IsDefault && DresserReadbackAdmission.Accept(contract, slots.SetItem(1, new(0, null))).IsDefault,
            "Dresser unloaded/incomplete/misindexed slots became a loaded empty view.");
        slots = slots.SetItem(0, new(0, new(AssetNamespace.Item, 42, true))).SetItem(1, new(1, new(AssetNamespace.Item, 9000), Partial));
        var owned = DresserReadbackAdmission.Accept(contract, slots);
        check(owned.Length == 3 && owned.All(value => value.Quantity == 1) && owned.Count(value => value.Asset == new AssetKey(AssetNamespace.Item, 42, true)) == 1 &&
            owned.Count(value => value.Asset == new AssetKey(AssetNamespace.Item, 42)) == 1 && owned.All(value => value.Asset.Id is not (43 or 9000)),
            "Partial outfit inferred absent pieces, counted its header or lost normal/HQ separation.");
        foreach (var bad in new[]
        {
            slots.SetItem(1, new(1, new(AssetNamespace.Item, 9000))),
            slots.SetItem(1, new(1, new(AssetNamespace.Item, 9000), [true])),
            slots.SetItem(1, new(1, new(AssetNamespace.Item, 9000), Partial.SetItem(0, true))),
            slots.SetItem(1, new(1, new(AssetNamespace.Item, 9000), Enumerable.Repeat(false, 11).ToImmutableArray())),
            slots.SetItem(1, new(1, new(AssetNamespace.Item, 9000, true), Partial)),
            slots.SetItem(1, new(1, new(AssetNamespace.Item, 99999))),
            slots.SetItem(0, new(0, new(AssetNamespace.Item, 42, isCollectable: true, collectability: 600))),
        }) check(DresserReadbackAdmission.Accept(contract, bad).IsDefault, "Unsupported dresser/set frame was partly counted.");
        var s = new LedgerSession(Guid.NewGuid(), Character); var p = Projector(s);
        check(p.Project(default, At, 0).Observation is null, "Unloaded dresser created a zero baseline.");
        var zero = p.Project(empty, At, 1).Observation!;
        var baseline = p.Project(owned, At.AddSeconds(1), 2).Observation!;
        check(zero.Updates[0] is { IsBaseline: true, Values.IsEmpty: true } && baseline.IsValid && baseline.Updates[0].Values.All(value => value.Before == 0) &&
            baseline.Flows.IsEmpty && p.Project(owned, At, 3).Observation is null, "Dresser baseline/tick created income or unknown instead of zero.");
        var reduced = DresserReadbackAdmission.Accept(contract, slots.SetItem(1, new(1, new(AssetNamespace.Item, 9000), Partial.SetItem(5, false))));
        var removal = p.Project(reduced, At.AddSeconds(2), 4).Observation!;
        check(removal.Updates[0].Values.Single() is { Before: 1, After: 0 } && removal.Flows.IsEmpty, "Outfit piece removal created spending or erased its original zero.");
        var lost = p.Project(default, At, 5); var recovery = p.Project(empty, At.AddSeconds(3), 6).Observation!;
        check(lost.Gaps.SequenceEqual([Domain]) && recovery.Updates[0].IsBaseline && recovery.Updates[0].Epoch > removal.Updates[0].Epoch,
            "Dresser gap recovery continued old increment evidence.");
        var folder = Path.Combine(root, "dresser"); var path = Path.Combine(folder, "ledger.db");
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, s, LedgerPurpose.Offline))
        {
            foreach (var e in new[] { zero, baseline, removal })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Dresser fixture admission.");
            await writer.FlushAsync(); var dashboard = await reader.DashboardAsync(Filter);
            var knownZero = await reader.DashboardAsync(Filter with { ItemId = 44 });
            check(dashboard.Holdings.Length == 2 && dashboard.Holdings.All(h => h.Quantity == 1) && dashboard.Totals.IsEmpty &&
                knownZero.Holdings.IsEmpty && knownZero.Coverage.Single().Coverage == DomainCoverage.LastKnown,
                "Dresser current ownership retained stale zeros or lost complete-domain known-zero semantics.");
            var detail = await reader.DetailAsync((await reader.HistoryAsync(Filter)).Items.Single(row => row.Id == removal.Id).Commit);
            check(detail.Original!.Updates[0].Values.Single().After == 0 && detail.Decisions.Single() == Domain + ": applied", "Dresser zero compaction changed original history.");
            // Readding a compacted zero must validate against known absence=0 in the same complete domain.
            var readd = removal with { Id = removal.Id with { Sequence = 100 }, ObservedAt = At.AddSeconds(4),
                Updates = [removal.Updates[0] with { Values = [removal.Updates[0].Values[0] with { Before = 0, After = 1 }] }] };
            if (writer.TryEnqueue(readd) != AdmissionResult.Accepted) throw new InvalidOperationException("Dresser readd admission.");
            await writer.FlushAsync();
            check((await reader.DashboardAsync(Filter)).Holdings.Length == 3, "Compacted dresser zero failed a subsequent exact Before0 increment.");
            writer.ReportGap(s, lost.Gaps, "synthetic dresser unload"); await writer.FlushAsync();
            check((await reader.DashboardAsync(Filter)).Coverage.Single().Coverage == DomainCoverage.Gap && (await reader.DashboardAsync(Filter)).Holdings.Length == 3,
                "Dresser unload erased last-known ownership instead of marking a gap.");
            recovery = recovery with { Id = recovery.Id with { Sequence = 101 } };
            if (writer.TryEnqueue(recovery) != AdmissionResult.Accepted) throw new InvalidOperationException("Dresser recovery admission.");
            await writer.FlushAsync();
            check((await reader.DashboardAsync(Filter)).Holdings.IsEmpty && (await reader.DashboardAsync(Filter)).Coverage.Single().Coverage == DomainCoverage.LastKnown,
                "Complete empty dresser recovery kept stale pieces.");
        }
        await LargeAsync(folder, check);
        Console.WriteLine("Dresser ordinary/HQ/partial sets, unknown/empty/gaps, original zero history, complete large atomic replacement, CSV/browser/backup and queue bounds passed.");
    }

    private static async Task LargeAsync(string folder, Action<bool, string> check)
    {
        var gear = Enumerable.Range(20000, 8800).Select(id => (uint)id).ToImmutableHashSet();
        var sets = Enumerable.Range(0, 800).ToImmutableDictionary(i => (uint)(10000 + i), i => Enumerable.Range(20000 + i * 11, 11).Select(id => (uint)id).ToImmutableArray());
        var slots = Enumerable.Range(0, 800).Select(i => new DresserSlotCopy(i, new(AssetNamespace.Item, (uint)(10000 + i)), Enumerable.Repeat(true, 11).ToImmutableArray())).ToImmutableArray();
        var owned = DresserReadbackAdmission.Accept(new(gear, sets), slots);
        check(owned.Length == 8800 && owned.Select(value => value.Asset).Distinct().Count() == 8800, "Maximum complete dresser view silently truncated pieces.");
        var s = new LedgerSession(Guid.NewGuid(), Character); var p = Projector(s);
        var first = p.Project(owned, At, 1).Observation!;
        var next = owned.Select(value => new InventoryValue(new(AssetNamespace.Item, value.Asset.Id + 10000), 1)).ToImmutableArray();
        var replacement = p.Project(next, At.AddSeconds(1), 2).Observation!;
        check(first.IsValid && replacement.IsValid && replacement.Updates[0].Values.Length == 17600 &&
            replacement.Updates[0].Values.Count(value => value.After == 0) == 8800 && first.EstimatedBytes + replacement.EstimatedBytes < 32 * 1024 * 1024,
            "Dresser atomic bound cannot represent both sides of a complete disjoint replacement.");
        check(!(first with { Id = first.Id with { Source = "ordinary" }, ContractVersion = "ordinary" }).IsValid &&
            !(first with { Updates = [first.Updates[0] with { Domain = new("character", Character.ContentId, 0) }] }).IsValid &&
            !(first with { Updates = [first.Updates[0] with { Values = [first.Updates[0].Values[0] with { After = 801 }] }] }).IsValid,
            "Dresser large-source exception weakened source/domain/per-item bounds.");
        var path = Path.Combine(folder, "large", "ledger.db"); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var calls = 0; var timer = Stopwatch.StartNew();
        var hooks = new LedgerWriteHooks { AfterObservation = _ => { if (Interlocked.Increment(ref calls) == 1) throw new IOException("synthetic large dresser atomic retry"); } };
        await using (var writer = await LedgerWorkspace.OpenForChecksAsync(path, s, LedgerPurpose.Offline, null, hooks))
        {
            foreach (var e in new[] { first, replacement })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Large dresser fixture admission.");
            await writer.FlushAsync(); timer.Stop();
            var dashboard = await reader.DashboardAsync(Filter);
            check(calls >= 3 && dashboard.Holdings.Length == 8800 && dashboard.Holdings.All(h => h.Quantity == 1 && h.Asset.Id >= 30000) &&
                dashboard.Totals.IsEmpty && dashboard.Coverage.Single().Coverage == DomainCoverage.LastKnown,
                "Large dresser retry lost ownership, duplicated it, exceeded current display bounds or created income.");
            var rows = await reader.HistoryAsync(Filter);
            check(rows.Items.Length == 2 && (await reader.DetailAsync(rows.Items.Single(row => row.Id == replacement.Id).Commit)).Original!.Updates[0].Values.Length == 17600,
                "Large dresser replacement did not preserve both original sides atomically.");
            check(await LedgerDataManagement.ExportCsvAsync(reader, Filter, Path.Combine(folder, "large.csv")) == 26400,
                "Dresser whole CSV truncated a maximum replacement.");
            var browser = new LedgerBrowser(includeCaptureScope: true);
            try
            {
                browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation; browser.Refresh(Filter, false); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Purpose == LedgerPurpose.Offline && browser.State.CaptureScope is null &&
                    browser.State.Dashboard!.Holdings.Length == 8800 && CharacterCaptureScope.Build(Character, browser.State.Dashboard, Domain.ToString()) is { Supported: 1, LastKnown: 1 },
                    "Large dresser source did not reach the saved location/browser path or relabeled offline data.");
            }
            finally { await browser.StopAsync(); }
            var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "large-backup"));
            check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline)).Observations == 2,
                "Large dresser consistent backup lost observations.");
        }
        var nextSession = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, nextSession, LedgerPurpose.Offline))
        {
            var baseline = Projector(nextSession).Project([new InventoryValue(new(AssetNamespace.Item, 42), 1)], At.AddSeconds(3), 1).Observation!;
            if (writer.TryEnqueue(baseline) != AdmissionResult.Accepted) throw new InvalidOperationException("Dresser restart admission.");
            await writer.FlushAsync();
            check(baseline.Updates[0].IsBaseline && baseline.Updates[0].Values[0].Before is null && (await reader.DashboardAsync(Filter)).Holdings.Single().Asset.Id == 42,
                "Dresser restart reused old increments or retained another session's ownership.");
        }
        var rejectedPath = Path.Combine(folder, "limited-queue", "ledger.db");
        await using (var writer = await LedgerWorkspace.OpenAsync(rejectedPath, s, LedgerPurpose.Offline, new(QueueBytes: first.EstimatedBytes - 1)))
        {
            check(writer.TryEnqueue(first) == AdmissionResult.QueueFull, "Dresser byte budget silently truncated/admitted an oversized queued frame.");
            await writer.FlushAsync();
            var snapshot = await new LedgerReader(rejectedPath, Character, LedgerPurpose.Offline).DashboardAsync(Filter);
            check(snapshot.Holdings.IsEmpty && snapshot.Coverage.Single().Coverage == DomainCoverage.Gap, "Rejected dresser frame became a known empty location.");
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "benchmark.json"), JsonSerializer.Serialize(new { Slots = 800, MaximumOwnedPieces = 8800,
            ReplacementValues = 17600, AtomicRetryAndTwoWritesMs = timer.Elapsed.TotalMilliseconds, CsvRows = 26400,
            Scope = "Offline bounds/storage including injected transient IO retry; not native/getter/frame/game cost" }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
