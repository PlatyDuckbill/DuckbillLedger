using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class EquipmentScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9881);
    private static readonly AssetKey Gear = new(AssetNamespace.Item, 4220), Hq = new(AssetNamespace.Item, 4220, true);
    private static readonly LedgerDomain Domain = new("character", Character.ContentId, EquipmentObservation.Container), Bag = new("character", Character.ContentId, 0);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-10);
    private static readonly HistoryRange Range = new(At.AddDays(-1), At.AddDays(1));
    private static EquipmentAttributes Attributes(uint glamour = 0, byte stain = 0) => new([1, 2, 0, 0, 0], [0, 1, 0, 0, 0], [stain, 0], glamour);
    private static ImmutableArray<EquipmentSlotSnapshot> Slots(uint glamour = 0, byte stain = 0) => [new(0, Gear, Attributes(glamour, stain)), new(1, Hq, null), new(2, null, null)];
    private static CaptureEnvelope Quantity(LedgerSession session, long sequence, bool baseline, long before = 0, long after = 100) =>
        new(Character, new(session.Id, "equipment-body-test", sequence), At.AddSeconds(sequence), sequence, "offline-check/v1", "synthetic body quantities",
            [new(Bag, 1, baseline, true, [new(Gear, "bag", false, baseline ? null : before, after)]),
                new(Domain, 1, baseline, true, baseline ? [new(Gear, "equipped", false, null, 1)] : [])], []);
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or OperationCanceledException) { check(true, message); return; } check(false, message); }
    private sealed class Progress(Action<StatisticsExportProgress> action) : IProgress<StatisticsExportProgress>
    { public void Report(StatisticsExportProgress value) => action(value); }
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(","); var rows = new List<string[]>(); while (!parser.EndOfData) rows.Add(parser.ReadFields()!); return rows;
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "equipment"); var path = Path.Combine(folder, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        var projector = new CharacterEquipmentProjector(); projector.Begin(session);
        var contract = new EquipmentReadbackContract([Gear.Id, 123, 124], new Dictionary<ushort, ImmutableHashSet<byte>> { [1] = [0], [2] = [1] }.ToImmutableDictionary(), [4], [Gear.Id],
            new Dictionary<uint, byte> { [Gear.Id] = 2, [123] = 2, [124] = 1 }.ToImmutableDictionary());
        check(EquipmentAttributeAdmission.Accept(Gear, Attributes(123, 4), contract) && EquipmentAttributeAdmission.Accept(Hq, Attributes(), contract) &&
            !EquipmentAttributeAdmission.Accept(Gear, Attributes(999), contract) && !EquipmentAttributeAdmission.Accept(Gear, Attributes(0, 255), contract) &&
            !EquipmentAttributeAdmission.Accept(Gear, Attributes() with { Grades = [9, 1, 0, 0, 0] }, contract) &&
            !EquipmentAttributeAdmission.Accept(Gear, Attributes() with { Materia = [1, 2, 999, 0, 0] }, contract),
            "Equipment static sheet admission accepted unknown glamour/stain/materia/grade or rejected valid raw zero/HQ values.");
        var unknownMateria = new EquipmentAttributes(default, default, [4, 0], 123);
        check(unknownMateria.IsValid && EquipmentAttributeAdmission.Accept(new(AssetNamespace.Item, 123), unknownMateria, contract) &&
            !EquipmentAttributeAdmission.Accept(new(AssetNamespace.Item, 123), Attributes(), contract) &&
            JsonSerializer.Deserialize<EquipmentAttributes>(JsonSerializer.Serialize(unknownMateria)) is { Materia.IsDefault: true, Grades.IsDefault: true, GlamourId: 123 },
            "Non-meldable/date-backed equipment materia was zeroed/interpreted or erased independently valid dye/glamour.");
        check(EquipmentAttributeAdmission.Accept(new(AssetNamespace.Item, 124), new(default, default, [4], 0), contract) &&
            !EquipmentAttributeAdmission.Accept(new(AssetNamespace.Item, 124), new(default, default, [4, 0], 0), contract) &&
            JsonSerializer.Deserialize<EquipmentAttributes>(JsonSerializer.Serialize(new EquipmentAttributes(default, default, default, 0))) is { IsValid: true, Stains.IsDefault: true },
            "Dye-count eligibility fabricated an unused second dye channel or confused unavailable fields with observed zero.");
        var named = contract with { MateriaItems = new Dictionary<(ushort, byte), uint> { [(1, 0)] = 10001, [(2, 1)] = 10002 }.ToImmutableDictionary(),
            StainNames = new Dictionary<byte, string> { [4] = "synthetic stain" }.ToImmutableDictionary() };
        check(named.MateriaItem(1, 0) == 10001 && named.MateriaItem(2, 1) == 10002 && named.MateriaItem(1, 1) is null && named.MateriaItem(0, 0) is null &&
            contract.MateriaItem(1, 0) is null && named.StainNames[4] == "synthetic stain" && EquipmentAttributeAdmission.Accept(Gear, Attributes(), named),
            "Current-sheet labels used a guessed grade offset/zero or changed the underlying raw admission contract.");
        var baseline = projector.Project(Slots(), At, 1)!;
        check(baseline.IsValid && baseline.Equipment is { IsBaseline: true, Available: true } && baseline.Updates.IsEmpty && baseline.Flows.IsEmpty &&
            baseline.EstimatedBytes > 6000, "Equipment snapshot was invalid, shared financial/quantity fields or lacked queue accounting.");
        check(projector.Project(Slots(), At, 2) is null, "Structurally equal newly copied equipment arrays wrote another permanent tick.");
        var changed = projector.Project(Slots(123, 4), At.AddSeconds(1), 3)!;
        check(changed.Equipment is { IsBaseline: false } && changed.Equipment.Slots[0].Attributes is { GlamourId: 123 } && changed.IsValid,
            "Equipment-only changes were lost or marked as a quantity/income baseline.");
        var unavailable = projector.Project(default, At.AddSeconds(2), 4)!;
        check(unavailable.Equipment is { Available: false, Slots.IsEmpty: true } && projector.Project(default, At, 5) is null,
            "Unavailable equipment became empty/zero or repeated a gap every tick.");
        var recovered = projector.Project(Slots(), At.AddSeconds(3), 6)!;
        check(recovered.Equipment is { IsBaseline: true, Epoch: > 1 }, "Equipment availability recovery kept a stale baseline/epoch.");
        check(!(baseline with { Equipment = baseline.Equipment! with { Domain = new("character", 22, 1000) } }).IsValid &&
            !(baseline with { Equipment = baseline.Equipment! with { Slots = [new(1, Gear, Attributes())] } }).IsValid &&
            !(baseline with { Equipment = baseline.Equipment! with { Slots = [new(0, null, Attributes())] } }).IsValid &&
            !(baseline with { Equipment = baseline.Equipment! with { Slots = [new(0, Gear, Attributes() with { Grades = [1] })] } }).IsValid,
            "Foreign owners, nonphysical slot indexes, fake empty attributes or malformed array lengths were admitted.");
        check(!(baseline with { Equipment = null }).IsValid && !(baseline with { Id = baseline.Id with { Source = "other" } }).IsValid &&
            !(baseline with { Updates = Quantity(session, 1, true).Updates }).IsValid,
            "Equipment contract could be spoofed/mixed with quantity updates or persisted without its typed snapshot.");
        var legacy = Quantity(session, 1, true); var legacyJson = JsonSerializer.Serialize(legacy);
        check(!legacyJson.Contains("\"Equipment\"") && JsonSerializer.Deserialize<CaptureEnvelope>(legacyJson) is { Equipment: null, IsValid: true } &&
            JsonSerializer.Deserialize<CaptureEnvelope>(JsonSerializer.Serialize(baseline))!.Equipment!.Slots[0].Attributes!.SameValues(Attributes()),
            "Optional equipment extension changed old payload/hash shape or failed roundtrip.");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var oldPage = await reader.EquipmentAsync(Range);
        check(oldPage.Current is null && oldPage.Rows.IsEmpty, "A format1 database without equipment tables invented observed slots.");
        void Enqueue(CaptureEnvelope value) { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Equipment fixture admission failed."); }
        foreach (var value in new[] { legacy, baseline, changed, unavailable, recovered }) Enqueue(value);
        await writer.FlushAsync(); var page = await reader.EquipmentAsync(Range, pageSize: 2);
        check(page.Current is { Applied: true, Available: true, IsBaseline: true } && page.Current.Original!.Slots[0].Attributes!.GlamourId == 0 &&
            page.Rows.Length == 2 && page.Next is not null, "Current equipment, recovery baseline or bounded history was not stored.");
        var next = await reader.EquipmentAsync(Range, page.Next, page.Fence, page.Dataset, page.Revision, 2);
        check(next.Rows.Length == 2 && next.Next is null && next.Rows.Any(r => r.Original!.Slots[0].Attributes!.Stains[0] == 4),
            "Equipment history cursor lost original dye/slots or duplicated its boundary.");
        var dashboard = await reader.DashboardAsync(new(Range));
        check(dashboard.Holdings.Length == 2 && dashboard.Holdings.Sum(h => h.Quantity) == 101 && dashboard.Coverage.All(c => c.Coverage == DomainCoverage.LastKnown) &&
            dashboard.Totals.IsEmpty && dashboard.UnverifiedUpdates == 0 && (await reader.QuantityStatisticsAsync(new(Range), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.All(r => r.GapRecords == 0),
            "Equipment observations/gaps changed quantity holdings, coverage, finance or raw quantity gap statistics.");
        Enqueue(recovered); await writer.FlushAsync();
        check((await reader.EquipmentAsync(Range)).Rows.Length == 4, "Stable equipment retry duplicated its saved snapshot.");
        for (var i = 0; i < 205; i++) Enqueue(projector.Project(Slots((uint)(1000 + i)), At.AddSeconds(10 + i), 20 + i)!);
        await writer.FlushAsync(); var many = await reader.EquipmentAsync(Range);
        check(many.Rows.Length == 50 && many.Next is not null && many.Current!.Original!.Slots[0].Attributes!.GlamourId == 1204,
            "Equipment current view/history was truncated incorrectly beyond 200 observations.");
        check((await reader.EquipmentAsync(Range, fence: page.Fence, dataset: page.Dataset, revision: page.Revision)).Current!.Original!.Slots[0].Attributes!.GlamourId == 0,
            "Later equipment values leaked into a frozen current/history query.");
        var csvPath = Path.Combine(folder, "equipment.csv"); var count = await LedgerDataManagement.ExportEquipmentCsvAsync(reader, many, csvPath);
        var csv = Csv(csvPath); var data = csv.Skip(1).ToArray();
        check(count == 625 && data.Length == count && csv[0].Length == 18 && data.All(r => r.Length == 18 && r[2] == many.Fence.ToString()) &&
            data.Any(r => r[11] == "0" && r[13] == "1;2;0;0;0" && r[15] == "0;0" && r[16] == "0") &&
            data.Any(r => r[11] == "1" && r[12] == LedgerKeys.Asset(Hq) && r[13] == "" && r[16] == "") &&
            data.Any(r => r[11] == "2" && r[12] == "" && r[8] == "1") && data.Any(r => r[8] == "0" && r[11] == ""),
            "Full equipment CSV lost pages, raw zero/unknown/empty/gap distinctions, exact keys or source metadata.");
        var csvBefore = await File.ReadAllBytesAsync(csvPath);
        await Throws(() => LedgerDataManagement.ExportEquipmentCsvAsync(reader, many, csvPath), check, "Equipment CSV overwrote existing output.");
        var csvAfter = await File.ReadAllBytesAsync(csvPath);
        check(csvBefore.SequenceEqual(csvAfter) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Failed equipment CSV publication changed existing bytes or leaked partials.");
        using (var token = new CancellationTokenSource())
        {
            token.Cancel();
            await Throws(() => reader.EquipmentAsync(Range, cancellationToken: token.Token), check, "Equipment reader ignored cancellation.");
        }
        using (var token = new CancellationTokenSource())
        {
            var target = Path.Combine(folder, "cancel.csv");
            await Throws(() => LedgerDataManagement.ExportEquipmentCsvAsync(reader, many, target, new Progress(_ => token.Cancel()), token.Token), check, "Equipment CSV ignored mid-export cancellation.");
            check(!File.Exists(target) && !Directory.EnumerateFiles(folder, "*.partial-*").Any(), "Cancelled equipment export leaked output.");
        }
        await Throws(() => reader.EquipmentAsync(Range, dataset: Guid.NewGuid()), check, "Equipment accepted a foreign dataset.");
        await Throws(() => reader.EquipmentAsync(Range, revision: Guid.NewGuid()), check, "Equipment accepted a stale revision.");
        var browser = new LedgerBrowser();
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation;
            browser.Refresh(new(Range, ItemId: 9999, Confidence: Confidence.Confirmed, GapsOnly: true), false); await browser.PendingOperation;
            browser.LoadEquipment(); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Equipment!.Current!.Original!.Slots.Length == 3 && browser.State.Equipment.Rows.Length == 50,
                "Equipment browser applied unrelated financial/item filters or failed the saved source route.");
            var fence = browser.State.Equipment!.Fence; browser.NextEquipment(); await browser.PendingOperation;
            check(browser.State.Equipment!.Fence == fence && browser.State.Equipment.Rows.Length == 50, "Equipment next page changed its frozen source.");
            browser.ExportEquipment(Path.Combine(folder, "browser.csv")); await browser.PendingOperation;
            check(browser.State.Error is null && File.Exists(Path.Combine(folder, "browser.csv")) && browser.State.CsvProgress is null,
                "Equipment browser export was not connected or left active progress.");
            browser.Refresh(new(Range), false); await browser.PendingOperation;
            check(browser.State.Equipment is null, "Equipment prepared view survived a source/filter refresh.");
        }
        finally { await browser.StopAsync(); }
        await writer.DisposeAsync();
        var closedBefore = await File.ReadAllBytesAsync(path); await reader.EquipmentAsync(Range); var closedAfter = await File.ReadAllBytesAsync(path);
        check(closedBefore.SequenceEqual(closedAfter), "Closed equipment reads changed database bytes.");
        var backup = await LedgerDataManagement.BackupAsync(reader, Path.Combine(folder, "backup"));
        var preview = await LedgerDataManagement.PreviewRestoreAsync(reader, backup.Directory); RestoreResult? result = null; var restoreTarget = Path.Combine(folder, "restore.csv");
        await Throws(() => LedgerDataManagement.ExportEquipmentCsvAsync(reader, many, restoreTarget, new Progress(_ =>
        { result ??= LedgerDataManagement.RestoreClosedAsync(reader, preview).GetAwaiter().GetResult(); })), check, "Equipment CSV published after actual restore during paging.");
        var restored = await reader.EquipmentAsync(Range);
        check(result is not null && File.Exists(result.PreservedOriginal) && !File.Exists(restoreTarget) &&
            restored.Current!.Original!.Slots[0].Attributes!.GlamourId == 1204 && restored.Revision != many.Revision,
            "Equipment backup/restore lost original values or did not actually commit its competing revision.");
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "UPDATE Observations SET payload=NULL WHERE commit_id=$c", ("$c", restored.Current!.Commit));
        check((await reader.EquipmentAsync(Range)).Current is { Available: false, Original: null }, "Missing original equipment snapshot invented usable zero-valued attributes.");
        await NewSessionAsync(path, reader, check);
        await QueueAsync(Path.Combine(folder, "queue.db"), check);
        await AtomicAsync(Path.Combine(folder, "atomic.db"), check);
        await UnknownMateriaAsync(Path.Combine(folder, "unknown-materia.db"), check);
        await BenchmarkAsync(folder, check);
        Console.WriteLine("Equipped raw attribute snapshots, zero/unknown/empty, independent quantities/gaps/queue, legacy/CSV/browser/restore and atomic retry passed.");
    }

    private static async Task NewSessionAsync(string path, LedgerReader reader, Action<bool, string> check)
    {
        var next = new LedgerSession(Guid.NewGuid(), Character);
        await using var writer = await LedgerWorkspace.OpenAsync(path, next, LedgerPurpose.Offline);
        check((await reader.EquipmentAsync(Range)).Current is { Available: false }, "Clean reopen silently treated old equipment as a current-session baseline.");
        var p = new CharacterEquipmentProjector(); p.Begin(next); var first = p.Project(Slots(3333), At.AddMinutes(5), 1)!;
        check(writer.TryEnqueue(first) == AdmissionResult.Accepted, "New equipment session baseline was not admitted."); await writer.FlushAsync();
        check((await reader.EquipmentAsync(Range)).Current is { Applied: true, Available: true, Epoch: 1 } current && current.Original!.Slots[0].Attributes!.GlamourId == 3333,
            "Old-session sequence/epoch or block ticket rejected a fresh equipment baseline.");
        await writer.DisposeAsync();
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "UPDATE Sessions SET clean=0 WHERE id=$s", ("$s", next.Id.ToString("N")));
        var third = new LedgerSession(Guid.NewGuid(), Character);
        await using var reopened = await LedgerWorkspace.OpenAsync(path, third, LedgerPurpose.Offline);
        check((await reader.EquipmentAsync(Range)).Current is { Available: false } gap && gap.Reason.Contains("unclean previous"),
            "Global unclean-session gap failed to invalidate equipment independently of its original payload.");
        p.Begin(third); if (reopened.TryEnqueue(p.Project(Slots(), At.AddMinutes(6), 1)!) != AdmissionResult.Accepted) throw new InvalidOperationException("unclean equipment recovery fixture");
        await reopened.FlushAsync();
        check((await reader.EquipmentAsync(Range)).Current is { Available: true, Applied: true }, "Equipment failed fresh-session baseline recovery after an unclean global gap.");
    }

    private static async Task QueueAsync(string path, Action<bool, string> check)
    {
        using var release = new ManualResetEventSlim(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var hold = 0;
        var hooks = new LedgerWriteHooks { BeforeTransaction = () => { if (Interlocked.Exchange(ref hold, 0) == 1) { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("equipment queue gate"); } } };
        var session = new LedgerSession(Guid.NewGuid(), Character); var p = new CharacterEquipmentProjector(); p.Begin(session);
        await using var writer = await LedgerWorkspace.OpenForChecksAsync(path, session, LedgerPurpose.Offline, new(QueueCapacity: 2, BatchSize: 1, CommitMilliseconds: 10), hooks);
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        try
        {
            if (writer.TryEnqueue(Quantity(session, 1, true)) != AdmissionResult.Accepted) throw new InvalidOperationException("queue setup"); await writer.FlushAsync();
            if (writer.TryEnqueue(p.Project(Slots(), At, 1)!) != AdmissionResult.Accepted) throw new InvalidOperationException("queue gear setup"); await writer.FlushAsync();
            var original = await reader.EquipmentAsync(Range);
            Volatile.Write(ref hold, 1); if (writer.TryEnqueue(Quantity(session, 2, false, 100, 99)) != AdmissionResult.Accepted) throw new InvalidOperationException("queue body hold");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            check(writer.TryEnqueue(p.Project(Slots(10), At.AddSeconds(2), 2)!) == AdmissionResult.Accepted &&
                writer.TryEnqueue(p.Project(Slots(11), At.AddSeconds(3), 3)!) == AdmissionResult.QueueFull, "Equipment queue fixture did not actually queue then reject a snapshot.");
            release.Set(); await writer.FlushAsync();
            var dropped = await reader.EquipmentAsync(Range); var dashboard = await reader.DashboardAsync(new(Range));
            check(dropped.Current is { Available: false, Applied: false } && dropped.Rows.Any(r => r.Reason.Contains("late equipment")) &&
                dashboard.Holdings.Single(h => h.Domain == Bag).Quantity == 99 && dashboard.Coverage.All(c => c.Coverage == DomainCoverage.LastKnown),
                "Pre-gap queued equipment healed an overflow or an attribute-only overflow invalidated quantity coverage.");
            check((await reader.EquipmentAsync(Range, fence: original.Fence, dataset: original.Dataset, revision: original.Revision)).Current is { Available: true } &&
                (await reader.QuantityStatisticsAsync(new(Range), StatisticsPeriod.Day, TimeZoneInfo.Utc)).Rows.All(r => r.GapRecords == 0),
                "Equipment-only queue gap leaked into frozen equipment or independent quantity period gaps.");
            p.Invalidate(); if (writer.TryEnqueue(p.Project(Slots(12), At.AddSeconds(4), 4)!) != AdmissionResult.Accepted) throw new InvalidOperationException("queue recovery"); await writer.FlushAsync();
            check((await reader.EquipmentAsync(Range)).Current is { Applied: true, Available: true }, "Equipment queue recovery did not accept a new post-gap baseline.");
            entered = new(TaskCreationOptions.RunContinuationsAsynchronously); release.Reset(); Volatile.Write(ref hold, 1);
            if (writer.TryEnqueue(Quantity(session, 3, false, 99, 98)) != AdmissionResult.Accepted) throw new InvalidOperationException("dual gap fixture");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            writer.ReportGap(session, [Domain], "synthetic quantity gap"); writer.ReportEquipmentGap(session, "synthetic equipment gap");
            release.Set(); await writer.FlushAsync();
            check((await reader.EquipmentAsync(Range)).Current is { Available: false } &&
                (await reader.DashboardAsync(new(Range))).Coverage.Single(c => c.Domain == Domain).Coverage == DomainCoverage.Gap,
                "Quantity and equipment control-plane gaps with the same physical domain overwrote each other.");
        }
        finally { release.Set(); }
    }

    private static async Task AtomicAsync(string path, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var p = new CharacterEquipmentProjector(); p.Begin(session); var failures = 0;
        var hooks = new LedgerWriteHooks { AfterObservation = _ => { if (Interlocked.Increment(ref failures) == 1) throw new IOException("synthetic equipment transaction retry"); } };
        await using var writer = await LedgerWorkspace.OpenForChecksAsync(path, session, LedgerPurpose.Offline, new(CommitMilliseconds: 10), hooks);
        if (writer.TryEnqueue(p.Project(Slots(55), At, 1)!) != AdmissionResult.Accepted) throw new InvalidOperationException("atomic equipment fixture"); await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var page = await reader.EquipmentAsync(Range);
        check(failures >= 2 && page.Rows.Length == 1 && page.Current is { Applied: true, Available: true } && writer.Status.Error is null,
            "Retry after equipment transaction failure left orphaned headers, duplicate snapshots or stale error state.");
    }

    private static async Task BenchmarkAsync(string folder, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var p = new CharacterEquipmentProjector(); p.Begin(session);
        ImmutableArray<EquipmentSlotSnapshot> FullSlots(uint glamour) => Enumerable.Range(0, EquipmentObservation.MaximumSlots)
            .Select(slot => new EquipmentSlotSnapshot(slot, Gear, Attributes(glamour))).ToImmutableArray();
        p.Project(FullSlots(0), At, 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread(); var timer = System.Diagnostics.Stopwatch.StartNew(); var repeated = 0;
        for (var i = 1; i <= 10000; i++) if (p.Project(FullSlots(0), At, i) is not null) repeated++;
        var projectionMs = timer.Elapsed.TotalMilliseconds; var projectionAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        check(repeated == 0, "Repeated maximum-size equipment copies created permanent observations without meaningful slot changes.");
        var path = Path.Combine(folder, "benchmark.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        p.Begin(session); timer.Restart();
        for (var i = 0; i < 1000; i++)
        {
            if (writer.TryEnqueue(p.Project(FullSlots((uint)i), At.AddMilliseconds(i), i)!) != AdmissionResult.Accepted) throw new InvalidOperationException("equipment benchmark admission");
            if (i % 100 == 0) await writer.FlushAsync();
        }
        await writer.FlushAsync(); var writeMs = timer.Elapsed.TotalMilliseconds; var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        timer.Restart(); var page = await reader.EquipmentAsync(Range); var readMs = timer.Elapsed.TotalMilliseconds;
        check(page.Rows.Length == 50 && page.Next is not null && page.Current!.Original!.Slots.Length == 14 && page.Current.Original.Slots[0].Attributes!.GlamourId == 999,
            "Maximum-slot saved equipment benchmark lost current attributes or bounded history.");
        await File.WriteAllTextAsync(Path.Combine(folder, "benchmark.json"), JsonSerializer.Serialize(new
        { Slots = 14, UnchangedCopies = 10000, RecordedUnchanged = repeated, ProjectionMs = projectionMs, ProjectionAllocatedBytes = projectionAllocated,
            SavedObservations = 1000, WriteMs = writeMs, CurrentAndFirst50Ms = readMs, Runtime = Environment.Version.ToString(),
            Scope = "Synthetic immutable managed projection/storage only; no native read, actual game lifetime or frame performance" }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task UnknownMateriaAsync(string path, Action<bool, string> check)
    {
        var session = new LedgerSession(Guid.NewGuid(), Character); var p = new CharacterEquipmentProjector(); p.Begin(session);
        ImmutableArray<EquipmentSlotSnapshot> Frame() => [new(0, Gear, new(default, default, [4, 0], 123))];
        var first = p.Project(Frame(), At, 1)!;
        check(p.Project(Frame(), At, 2) is null, "Unobserved materia arrays made unchanged dye/glamour repeat a permanent equipment snapshot.");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        if (writer.TryEnqueue(first) != AdmissionResult.Accepted) throw new InvalidOperationException("unknown materia fixture"); await writer.FlushAsync();
        var reader = new LedgerReader(path, Character, LedgerPurpose.Offline); var page = await reader.EquipmentAsync(Range);
        var target = path + ".csv"; await LedgerDataManagement.ExportEquipmentCsvAsync(reader, page, target); var row = Csv(target).Skip(1).Single();
        check(page.Current is { Available: true, Applied: true } && page.Current.Original!.Slots[0].Attributes is { Materia.IsDefault: true } &&
            row[13] == "" && row[14] == "" && row[15] == "4;0" && row[16] == "123",
            "Saved equipment/CSV conflated unknown materia with known zero or discarded observed dyes/glamour.");
    }
}
