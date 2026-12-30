using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class CabinetScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9893);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static LedgerDomain Domain => new("character", Character.ContentId, CharacterCabinetProjector.Container);
    private static readonly HistoryFilter Filter = new(new(At.AddDays(-1), At.AddDays(1)), Domain: Domain.ToString());
    private static readonly ImmutableArray<uint> Catalog = Enumerable.Range(2, 4096).Select(id => (uint)id).ToImmutableArray();
    private static CharacterCabinetProjector Projector(LedgerSession session) { var p = new CharacterCabinetProjector(); p.Begin(session); return p; }
    private static void Reject(Action action, Action<bool, string> check, string label)
    { try { action(); } catch (ArgumentException) { check(true, label); return; } check(false, label); }

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), Character); var p = Projector(s);
        var contract = new CabinetReadbackContract(Catalog.Select((id, i) => new CabinetCatalogItem((uint)i, id)).ToImmutableArray());
        check(contract.IsValid && !(contract with { Items = contract.Items.Add(contract.Items[0]) }).IsValid &&
            !(contract with { Items = [new(0, 2), new(1, 2)] }).IsValid &&
            !(contract with { Items = [new(65536, 2)] }).IsValid, "Cabinet catalog lost bound/unique row/item guards.");
        check(p.Project(default, At, 0) is { Observation: null, Gaps.IsEmpty: true }, "Unloaded armoire became empty or a fake gap.");
        var empty = p.Project([], At, 1).Observation!;
        check(empty.IsValid && empty.Updates.Single() is { IsBaseline: true, Values.IsEmpty: true } && empty.Flows.IsEmpty,
            "Loaded empty armoire did not establish a complete zero baseline.");
        check(p.Project([], At, 2).Observation is null, "Unchanged armoire recorded a tick.");
        check(p.Project(default, At, 3).Gaps.SequenceEqual([Domain]) && p.Project(default, At, 4).Gaps.IsEmpty, "Armoire unavailable lost or repeated its gap.");
        var baseline = p.Project(Catalog, At, 5).Observation!;
        check(baseline.IsValid && baseline.Updates.Single().Values.Length == 4096 && baseline.Updates.Single().Values.All(v => v.Before is null && v.After == 1) && baseline.Flows.IsEmpty,
            "Complete large armoire silently truncated or created income.");
        check(!(baseline with { Id = baseline.Id with { Source = "ordinary-capture" }, ContractVersion = "ordinary-capture" }).IsValid &&
            !(baseline with { Updates = [baseline.Updates[0] with { Domain = new("character", Character.ContentId, 0) }] }).IsValid &&
            !(baseline with { Updates = [baseline.Updates[0] with { Values = [baseline.Updates[0].Values[0] with { After = 2 }] }] }).IsValid,
            "Armoire exception weakened other source/domain/quantity bounds.");
        Reject(() => p.Project([2, 2], At, 6), check, "Duplicate armoire item accepted.");
        Reject(() => p.Project([1], At, 6), check, "Armoire accepted gil.");
        Reject(() => p.Project(Catalog.Add(9999), At, 6), check, "Over-cap armoire accepted.");
        check(p.Project(Catalog, At, 6).Observation is null, "Rejected input mutated the last known armoire.");
        var removal = p.Project(Catalog.RemoveAt(0), At.AddSeconds(1), 7).Observation!;
        check(removal.Updates.Single().Values.Single() is { Before: 1, After: 0 } && removal.Flows.IsEmpty, "Armoire withdrawal became spending or absence.");
        var unavailable = p.Project(default, At, 8);
        var recovered = p.Project([], At.AddSeconds(2), 9).Observation!;
        check(unavailable.Gaps.SequenceEqual([Domain]) && recovered.Updates[0].IsBaseline && recovered.Updates[0].Epoch > removal.Updates[0].Epoch,
            "Armoire recovered across a gap as an incremental transaction.");
        var folder = Path.Combine(root, "cabinet"); var path = Path.Combine(folder, "ledger.db");
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        // Initial transaction fails after writing rows; the entire 4096-value baseline must retry atomically.
        var failures = 0;
        var hooks = new LedgerWriteHooks { AfterObservation = _ => { if (Interlocked.Increment(ref failures) == 1) throw new IOException("synthetic armoire atomic retry"); } };
        var timer = Stopwatch.StartNew();
        await using (var writer = await LedgerWorkspace.OpenForChecksAsync(path, s, LedgerPurpose.Offline, null, hooks))
        {
            foreach (var e in new[] { baseline, removal })
                if (writer.TryEnqueue(e) != AdmissionResult.Accepted) throw new InvalidOperationException("Armoire fixture admission.");
            await writer.FlushAsync(); timer.Stop();
            var dashboard = await reader.DashboardAsync(Filter);
            check(dashboard.Holdings.Length == 4096 && dashboard.Holdings.Count(h => h.Quantity == 0) == 1 && dashboard.Totals.IsEmpty && dashboard.Coverage.Single().Coverage == DomainCoverage.LastKnown && failures >= 3,
                "Large armoire retry lost/duplicated values or financial totals.");
            var history = await reader.HistoryAsync(Filter);
            check(history.Items.Length == 2 && (await reader.DetailAsync(history.Items.Single(row => row.Id == baseline.Id).Commit)).Original!.Updates[0].Values.Length == 4096,
                "Armoire did not preserve the whole original snapshot.");
            var exported = Path.Combine(folder, "armoire.csv");
            check(await LedgerDataManagement.ExportCsvAsync(reader, Filter, exported) == 4097, "Armoire raw CSV truncated a large baseline.");
            var browser = new LedgerBrowser(includeCaptureScope: true);
            try
            {
                browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation; browser.Refresh(Filter, false); await browser.PendingOperation;
                check(browser.State.Error is null && browser.State.Purpose == LedgerPurpose.Offline && browser.State.CaptureScope is null && browser.State.Dashboard!.Holdings.Length == 4096 &&
                    CharacterCaptureScope.Build(Character, browser.State.Dashboard, Domain.ToString()) is { Supported: 1, LastKnown: 1 },
                    "Armoire saved query did not reach the shared browser/location view.");
            }
            finally { await browser.StopAsync(); }
            writer.ReportGap(s, [Domain], "synthetic unload"); await writer.FlushAsync();
            check((await reader.DashboardAsync(Filter)).Coverage.Single().Coverage == DomainCoverage.Gap && (await reader.DashboardAsync(Filter)).Holdings.Length == 4096,
                "Armoire unload erased last-known history or invented zero.");
            if (writer.TryEnqueue(recovered) != AdmissionResult.Accepted) throw new InvalidOperationException("Armoire recovery admission.");
            await writer.FlushAsync();
            check((await reader.DashboardAsync(Filter)).Holdings.IsEmpty && (await reader.DashboardAsync(Filter)).Coverage.Single().Coverage == DomainCoverage.LastKnown,
                "Complete empty armoire recovery retained stale positive holdings.");
            var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
            check((await LedgerDataManagement.ValidateBackupAsync(backup.Directory, Character, LedgerPurpose.Offline)).LastCommit > 0,
                "Armoire backup invalid.");
        }
        var next = new LedgerSession(Guid.NewGuid(), Character);
        await using (var writer = await LedgerWorkspace.OpenAsync(path, next, LedgerPurpose.Offline))
        {
            var first = Projector(next).Project([12], At.AddSeconds(5), 1).Observation!;
            check(first.Updates[0].IsBaseline && first.Updates[0].Values[0].Before is null, "New character session inherited armoire quantity evidence.");
            if (writer.TryEnqueue(first) != AdmissionResult.Accepted) throw new InvalidOperationException("Armoire restart admission.");
            await writer.FlushAsync();
            check((await reader.DashboardAsync(Filter)).Holdings.Single().Asset.Id == 12, "Armoire restart baseline failed.");
        }
        var overflow = Projector(s); overflow.Project(Catalog, At, 1);
        check(overflow.Project(Catalog.Select(id => id + 10000).ToImmutableArray(), At, 2).Gaps.SequenceEqual([Domain]),
            "Disjoint oversized armoire update truncated its removal side.");
        await File.WriteAllTextAsync(Path.Combine(folder, "benchmark.json"), JsonSerializer.Serialize(new { Items = 4096, AtomicRetryAndTwoWritesMs = timer.Elapsed.TotalMilliseconds,
            Scope = "Offline managed storage incl. injected transient IO retry; not game/native/frame cost" }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Complete armoire catalog, unknown/empty/4096 bounds, isolated gaps, atomic retry, saved browser/CSV/backup and session baseline passed.");
    }
}
