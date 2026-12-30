using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class FilteredHistoryReview
{
    public static async Task RunAsync(string path, string outputRoot)
    {
        using var db = SqliteRuntime.Open(path, true, create: false);
        if (SqliteRuntime.Long(db, "SELECT purpose FROM Metadata WHERE id=1") != (int)LedgerPurpose.Offline)
            throw new InvalidDataException("Filtered review accepts synthetic Offline databases only.");
        var character = new CharacterKey((GameRegion)SqliteRuntime.Long(db, "SELECT region FROM Metadata WHERE id=1"),
            ulong.Parse(SqliteRuntime.String(db, "SELECT character_id FROM Metadata WHERE id=1"), System.Globalization.NumberStyles.HexNumber));
        var reader = new LedgerReader(path, character, LedgerPurpose.Offline);
        var all = new HistoryFilter(new(DateTimeOffset.UnixEpoch, DateTimeOffset.UtcNow.AddYears(1)));
        var first = await reader.ActivitiesAsync(all);
        var middle = SqliteRuntime.Long(db, "SELECT (min(observed)+max(observed))/2 FROM Observations");
        var deep = new HistoryCursor(middle, long.MaxValue);
        var item = checked((uint)SqliteRuntime.Long(db, "SELECT min(item_id) FROM QuantityChanges"));
        var missing = new LedgerDomain("character", character.ContentId, 99999).ToString();
        var cases = new[] {
            ("all", all, (HistoryCursor?)null), ("deep", all, deep),
            ("present-item", all with { ItemId = item }, null),
            ("missing-item", all with { ItemId = uint.MaxValue }, null),
            ("missing-domain", all with { Domain = missing }, null),
            ("item-missing-domain", all with { ItemId = item, Domain = missing }, null),
            ("estimated-only", all with { Confidence = Confidence.Estimated }, null),
            ("gaps-only", all with { GapsOnly = true }, null) };
        var samples = new List<object>();
        foreach (var (name, filter, cursor) in cases)
        foreach (var raw in new[] { false, true })
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
            int? count = null; var cancelled = false;
            try
            {
                count = raw ? (await reader.HistoryAsync(filter, cursor: cursor, fence: first.Fence, dataset: first.Dataset, revision: first.Revision, cancellationToken: cancellation.Token)).Items.Length
                    : (await reader.ActivitiesAsync(filter, cursor: cursor, fence: first.Fence, dataset: first.Dataset, revision: first.Revision, cancellationToken: cancellation.Token)).Items.Length;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { cancelled = true; }
            timer.Stop();
            var sample = new { Name = name, Raw = raw, Milliseconds = timer.Elapsed.TotalMilliseconds, Rows = count, Cancelled = cancelled,
                ManagedMemoryDeltaBytes = GC.GetTotalMemory(true) - memory };
            samples.Add(sample); Console.WriteLine(JsonSerializer.Serialize(sample));
        }
        var output = Path.Combine(Path.GetFullPath(outputRoot), "filtered-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new {
            Path = Path.GetFullPath(path), Observations = SqliteRuntime.Long(db, "SELECT count(*) FROM Observations"), first.Fence, first.Dataset, first.Revision,
            Samples = samples, WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64, PeakWorkingSetBytes = Process.GetCurrentProcess().PeakWorkingSet64,
            DatabaseBytes = new FileInfo(path).Length, Runtime = Environment.Version.ToString(), OS = Environment.OSVersion.ToString(), Processors = Environment.ProcessorCount,
            Sqlite = SqliteRuntime.Version, Scope = "Synthetic Offline query-worker review; 5s cancellation budget per query, cache/JIT uncontrolled; not game performance"
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Filtered review: " + output);
    }
}
