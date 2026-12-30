using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;

internal static class EquipmentProjectionScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var s = new LedgerSession(Guid.NewGuid(), new(GameRegion.Korea, 9049)); var at = DateTimeOffset.UtcNow;
        var p = new CharacterEquipmentProjector(); p.Begin(s);
        ImmutableArray<EquipmentSlotSnapshot> Slots(int container) => Enumerable.Range(0, EquipmentObservation.MaximumSlotsFor(container)).Select(index =>
            index % 3 == 0 ? new EquipmentSlotSnapshot(index, new(AssetNamespace.Item, 9990), new([0, 0, 0, 0, 0], [0, 0, 0, 0, 0], [0, 0], 0)) :
            new EquipmentSlotSnapshot(index, null, null, index % 3 == 1)).ToImmutableArray();
        var a = EquipmentObservation.Containers.ToDictionary(type => type, Slots);
        var b = EquipmentObservation.Containers.ToDictionary(type => type, Slots);
        check(a.All(pair => p.Project(pair.Key, pair.Value, at, 0) is { Equipment.IsValid: true }), "Maximum-sized equipment baselines failed.");
        // Supply pre-created distinct immutable snapshots, so this sample measures projection
        // bookkeeping/comparison separately from native capture or input array allocations.
        for (var i = 0; i < 10; i++) foreach (var type in EquipmentObservation.Containers) p.Project(type, b[type], at, i);
        var allocated = GC.GetAllocatedBytesForCurrentThread(); var timer = Stopwatch.StartNew(); var emitted = 0;
        for (var i = 0; i < 1000; i++)
        foreach (var type in EquipmentObservation.Containers)
            if (p.Project(type, i % 2 == 0 ? a[type] : b[type], at, i + 10) is not null) emitted++;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated; var elapsed = timer.Elapsed.TotalMilliseconds;
        check(emitted == 0, "Structurally equal equipment copies repeated persistent observations.");
        var same = a[0];
        var invalid = same.SetItem(0, same[0] with { Slot = 1 });
        check(p.Project(0, invalid, at, 2000) is { Equipment.Available: false } && p.Project(0, same, at, 2001) is { Equipment.IsBaseline: true },
            "Fast comparison skipped invalid slot indexing or baseline recovery.");
        invalid = same.SetItem(0, same[0] with { Attributes = same[0].Attributes! with { Materia = [], Grades = [] } });
        check(p.Project(0, invalid, at, 2002) is { Equipment.Available: false }, "Fast comparison equated unknown materia with invalid empty arrays.");
        p.Project(0, same, at, 2003);
        check(p.Project(0, same.SetItem(0, same[0] with { Attributes = same[0].Attributes! with { GlamourId = 9991 } }), at, 2004) is { Equipment.Available: true, Equipment.IsBaseline: false },
            "Fast comparison discarded an actual attribute change.");
        check(p.Project(1, a[1], at, 2005) is null && p.Project(0, default, at, 2006) is { Equipment.Available: false },
            "One invalid equipment view affected another domain or fabricated known-empty state.");
        await File.WriteAllTextAsync(Path.Combine(root, "equipment-projection.json"), JsonSerializer.Serialize(new
        { Domains = EquipmentObservation.Containers.Length, Slots = a.Sum(pair => pair.Value.Length), Repetitions = 1000, Projections = 17000,
            Emitted = emitted, ManagedAllocatedBytes = bytes, Milliseconds = elapsed, Runtime = Environment.Version.ToString(),
            Scope = "Synthetic managed projection with pre-created immutable inputs only; no capture/native/game frame or lifetime measurement" }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"17-domain managed equipment projection: {elapsed:F2}ms/{bytes}B; no duplicate observations.");
    }
}
