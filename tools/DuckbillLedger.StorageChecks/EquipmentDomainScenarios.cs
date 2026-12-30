using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;
using Microsoft.VisualBasic.FileIO;

internal static class EquipmentDomainScenarios
{
    private static readonly CharacterKey Character = new(GameRegion.Korea, 9891);
    private static readonly DateTimeOffset At = DateTimeOffset.UtcNow.AddMinutes(-2);
    private static readonly HistoryRange Range = new(At.AddDays(-1), At.AddDays(1));
    private static LedgerDomain Domain(int container) => new("character", Character.ContentId, container);
    private static ImmutableArray<EquipmentSlotSnapshot> Slots(int count, uint glamour = 0) => Enumerable.Range(0, count).Select(i => i switch
    {
        0 => new EquipmentSlotSnapshot(0, new(AssetNamespace.Item, 42, true), new([1, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0], glamour)),
        1 => new EquipmentSlotSnapshot(1, null, null, true), _ => new EquipmentSlotSnapshot(i, null, null),
    }).ToImmutableArray();
    private static async Task Throws(Func<Task> action, Action<bool, string> check, string message)
    { try { await action(); } catch (Exception e) when (e is ArgumentException or InvalidOperationException or OperationCanceledException) { check(true, message); return; } check(false, message); }
    private static List<string[]> Csv(string path)
    {
        using var parser = new TextFieldParser(path, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = false };
        parser.SetDelimiters(","); var rows = new List<string[]>(); while (!parser.EndOfData) rows.Add(parser.ReadFields()!); return rows;
    }
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var folder = Path.Combine(root, "equipment-domains"); var path = Path.Combine(folder, "ledger.db"); var session = new LedgerSession(Guid.NewGuid(), Character);
        var p = new CharacterEquipmentProjector(); p.Begin(session);
        var bag = p.Project(0, Slots(60), At, 1)!; var armoury = p.Project(3200, Slots(50), At, 2)!; var equipped = p.Project(Slots(14), At, 3)!;
        check(EquipmentObservation.Containers.Length == 17 && bag.IsValid && armoury.IsValid && equipped.IsValid &&
            bag.Equipment!.Slots[1] is { IsNonEquipment: true, Asset: null } && bag.Equipment.Slots[2] is { IsNonEquipment: false, Asset: null },
            "Physical equipment domain capacities/other occupancy were rejected or conflated with empty slots.");
        check(p.Project(0, Slots(60), At, 4) is null && p.Project(3200, Slots(50), At, 5) is null &&
            JsonSerializer.Serialize(equipped).Contains("\"IsNonEquipment\":true") &&
            !JsonSerializer.Serialize(new EquipmentSlotSnapshot(0, null, null)).Contains("IsNonEquipment"),
            "Copied multi-domain values repeated permanent records or false/default occupancy changed legacy JSON.");
        var bad = p.Project(0, Slots(61), At, 6)!;
        check(bad.Equipment is { Available: false } && p.Project(3200, Slots(50), At, 7) is null &&
            p.Project(0, Slots(60), At, 8)!.Equipment is { IsBaseline: true, Epoch: > 1 }, "One malformed bag attribute view contaminated armoury or failed recovery.");
        check(!(bag with { Equipment = bag.Equipment! with { Slots = [new(0, new(AssetNamespace.Item, 42), null, true)] } }).IsValid,
            "Non-equipment occupancy could carry fabricated equipment identity/attributes.");
        p.Begin(session);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Offline);
        foreach (var container in EquipmentObservation.Containers)
            if (writer.TryEnqueue(p.Project(container, Slots(EquipmentObservation.MaximumSlotsFor(container)), At, container + 1)!) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Multi-domain equipment admission failed.");
        await writer.FlushAsync(); var reader = new LedgerReader(path, Character, LedgerPurpose.Offline);
        var first = await reader.EquipmentAsync(Range, domain: Domain(0));
        check(first.Selection == Domain(0) && first.Current!.Original!.Slots.Length == 60 && first.Rows.Length == 1 &&
            (await reader.EquipmentAsync(Range, domain: Domain(3200))).Current!.Original!.Slots.Length == 50 &&
            (await reader.EquipmentAsync(Range)).Current!.Domain == Domain(1000), "Selected bag/armoury data mixed with legacy default equipped history.");
        for (var i = 1; i <= 205; i++)
            if (writer.TryEnqueue(p.Project(0, Slots(60, (uint)i), At.AddSeconds(i), 4000 + i)!) != AdmissionResult.Accepted)
                throw new InvalidOperationException("Paged bag equipment admission failed.");
        await writer.FlushAsync(); var page = await reader.EquipmentAsync(Range, domain: Domain(0));
        var file = Path.Combine(folder, "bag.csv"); var count = await LedgerDataManagement.ExportEquipmentCsvAsync(reader, page, file); var csv = Csv(file);
        check(count == 206 * 60 && csv[0].Length == 18 && csv.Skip(1).All(r => r.Length == 18 && r[5] == Domain(0).ToString()) &&
            csv.Skip(1).Any(r => r[11] == "1" && r[17] == "NonEquipment" && r[12] == "") &&
            csv.Skip(1).Any(r => r[11] == "2" && r[17] == "Empty"), "Full selected-domain CSV lost pages, changed the old17 fields or merged other occupancy/empty.");
        check((await reader.EquipmentAsync(Range, fence: first.Fence, dataset: first.Dataset, revision: first.Revision, domain: Domain(0))).Current!.Original!.Slots[0].Attributes!.GlamourId == 0 &&
            (await reader.EquipmentAsync(Range, domain: Domain(3200))).Rows.Length == 1, "Late bag edits leaked across fence/domain into armoury.");
        writer.ReportEquipmentGap(session, "synthetic one-bag attributes gap", 0); await writer.FlushAsync();
        check((await reader.EquipmentAsync(Range, domain: Domain(0))).Current is { Available: false } &&
            (await reader.EquipmentAsync(Range, domain: Domain(3200))).Current is { Available: true } &&
            (await reader.DashboardAsync(new(Range))).Coverage.IsEmpty, "A bag-only attribute gap affected other equipment or quantity domain coverage.");
        await Throws(() => reader.EquipmentAsync(Range, domain: Domain(4)), check, "Unsupported equipment domain accepted.");
        await Throws(() => reader.EquipmentAsync(Range, domain: new("character", 55, 0)), check, "Foreign equipment owner accepted.");
        var browser = new LedgerBrowser();
        try
        {
            browser.Open(path, Character, LedgerPurpose.Offline); await browser.PendingOperation; browser.Refresh(new(Range), false); await browser.PendingOperation;
            browser.LoadEquipment(domain: Domain(0)); await browser.PendingOperation;
            check(browser.State.Error is null && browser.State.Equipment!.Selection == Domain(0) && browser.State.Equipment.Rows.Length == 50,
                "Browser bag equipment selector failed.");
            browser.NextEquipment(); await browser.PendingOperation;
            check(browser.State.Equipment!.Selection == Domain(0) && browser.State.Equipment.Rows.All(r => r.Domain == Domain(0)), "Equipment continuation silently returned to equipped items.");
            browser.LoadEquipment(domain: Domain(3200)); await browser.PendingOperation;
            var target = Path.Combine(folder, "armoury.csv"); browser.ExportEquipment(target); await browser.PendingOperation;
            check(browser.State.Error is null && Csv(target).Skip(1).All(r => r[5] == Domain(3200).ToString()) && Csv(target).Count == 51,
                "Browser selected armoury export used the previous bag/default selection.");
            browser.LoadEquipment(domain: Domain(4)); await browser.PendingOperation;
            check(browser.State.Error is not null && browser.State.Equipment is null, "Failed equipment selection retained another location's prepared values.");
        }
        finally { await browser.StopAsync(); }
        await writer.DisposeAsync();
        var next = new LedgerSession(Guid.NewGuid(), Character);
        await using (var reopened = await LedgerWorkspace.OpenAsync(path, next, LedgerPurpose.Offline))
        {
            foreach (var container in EquipmentObservation.Containers)
                check((await reader.EquipmentAsync(Range, domain: Domain(container))).Current is { Available: false }, "Clean session start omitted an equipment domain baseline fence.");
            p.Begin(next);
            foreach (var container in EquipmentObservation.Containers)
                if (reopened.TryEnqueue(p.Project(container, Slots(3), At.AddMinutes(6), container + 1)!) != AdmissionResult.Accepted) throw new InvalidOperationException("equipment rebaseline admission");
            await reopened.FlushAsync();
        }
        using (var db = SqliteRuntime.Open(path, false)) SqliteRuntime.Execute(db, "UPDATE Sessions SET clean=0 WHERE id=$s", ("$s", next.Id.ToString("N")));
        var third = new LedgerSession(Guid.NewGuid(), Character);
        await using (var reopened = await LedgerWorkspace.OpenAsync(path, third, LedgerPurpose.Offline))
        {
            var currents = new List<EquipmentSavedObservation>();
            foreach (var container in EquipmentObservation.Containers) currents.Add((await reader.EquipmentAsync(Range, domain: Domain(container))).Current!);
            check(currents.All(c => !c.Available && c.Reason.Contains("unclean previous")) && currents.Select(c => c.Commit).Distinct().Count() == 17,
                "Unclean global gap lost multi-domain markers or violated the legacy one-header-per-commit schema.");
        }
        Console.WriteLine("17 equipment domains, bag/armoury capacities, empty/other distinction, frozen selection/CSV/browser and clean/unclean multi-domain fences passed.");
    }
}
