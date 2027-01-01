using System.Collections.Immutable;
using System.Text.Json;
using DuckbillLedger.Core.Capture;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>One small file beside the ledger of a character, like the one of the retainers. The ledger's own format does not change.</summary>
public static class BozjaNotesFile
{
    public const int Version = 2, MaximumBytes = 256 * 1024;
    private sealed record Row(uint Action, int Count);
    private sealed record Content(int Version, uint? Mettle, uint Needed, DateTimeOffset? MettleAt, Row[] Stored, DateTimeOffset? StoredAt, Row[] Carried, DateTimeOffset? CarriedAt);

    public static string PathFor(string databasePath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "bozja.json");

    /// <summary>No file means that nothing was seen yet. An unreadable file is an error, not an empty state.</summary>
    public static BozjaNotes Read(string databasePath)
    {
        var path = PathFor(databasePath); if (!File.Exists(path)) return BozjaNotes.Empty;
        try
        {
            if (new FileInfo(path).Length > MaximumBytes) throw new InvalidDataException("The Bozja file is too large.");
            if (JsonSerializer.Deserialize<Content>(File.ReadAllText(path)) is not { Version: 1 or Version } content) throw new InvalidDataException("The Bozja file has an unknown version.");
            // The first version, which was never public, had one list for both places. Only its mettle is taken.
            var notes = content.Version == 1 ? BozjaNotes.Empty with { Mettle = content.Mettle, Needed = content.Needed, MettleAt = content.MettleAt } :
                new BozjaNotes(content.Mettle, content.Needed, content.MettleAt, Counts(content.Stored), content.StoredAt, Counts(content.Carried), content.CarriedAt);
            return notes.IsValid ? notes : throw new InvalidDataException("The Bozja file has impossible values.");
        }
        catch (Exception exception) when (exception is JsonException or NullReferenceException or ArgumentNullException) { throw new InvalidDataException("The Bozja file cannot be read.", exception); }
    }

    private static ImmutableArray<LostCount> Counts(Row[] rows) => [.. rows.Select(row => new LostCount(row.Action, row.Count))];
    private static Row[] Rows(ImmutableArray<LostCount> rows) => [.. rows.Select(row => new Row(row.Action, row.Count))];

    public static void Write(string databasePath, BozjaNotes notes)
    {
        if (!notes.IsValid) throw new ArgumentException("Invalid notes.", nameof(notes));
        var path = PathFor(databasePath); var temporary = path + ".tmp";
        // A stop in the middle leaves the previous file whole.
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, new Content(Version, notes.Mettle, notes.Needed, notes.MettleAt, Rows(notes.Stored), notes.StoredAt, Rows(notes.Carried), notes.CarriedAt)); stream.Flush(true); }
        File.Move(temporary, path, true);
    }
}

public sealed record SavedBozja(string DatabasePath, BozjaNotes Notes);

/// <summary>Follows Bozja for the character that is being recorded. Reading and writing the file never happens on the caller's thread.</summary>
public sealed class BozjaKeeper(Action<Exception>? reportError = null)
{
    private readonly object gate = new();
    private readonly BozjaTracker tracker = new();
    private string? path;
    private bool loaded, damaged, saving;
    private Task work = Task.CompletedTask;

    public SavedBozja? Current { get { lock (gate) return loaded ? new(path!, tracker.Notes) : null; } }
    public Task Pending { get { lock (gate) return work; } }

    public void Open(string databasePath)
    {
        lock (gate)
        {
            if (string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase)) return;
            path = databasePath; loaded = damaged = false; tracker.Begin();
            // Joins the last save, so that returning to a character reads what was just written.
            work = After(work, () => Load(databasePath));
        }
    }

    public void Reset() { lock (gate) tracker.Reset(); }

    public void Observe(string databasePath, BozjaReading reading, DateTimeOffset at)
    {
        lock (gate)
        {
            if (!loaded || !string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase) || !tracker.Observe(reading, at) || saving) return;
            saving = true; work = After(work, () => Save(databasePath));
        }
    }

    private static async Task After(Task before, Action next) { await before.ConfigureAwait(false); await Task.Run(next).ConfigureAwait(false); }

    private void Load(string databasePath)
    {
        var notes = BozjaNotes.Empty; var bad = false;
        try { notes = BozjaNotesFile.Read(databasePath); } catch (Exception exception) { bad = true; Report(exception); }
        lock (gate) { if (!string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase)) return; tracker.Load(notes); damaged = bad; loaded = true; }
    }

    private void Save(string databasePath)
    {
        BozjaNotes notes; bool keepOld;
        lock (gate) { saving = false; if (!string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase)) return; notes = tracker.Notes; keepOld = damaged; damaged = false; }
        try
        {
            var file = BozjaNotesFile.PathFor(databasePath); if (keepOld && File.Exists(file)) File.Move(file, file + ".unreadable", true);
            BozjaNotesFile.Write(databasePath, notes);
        }
        catch (Exception exception) { Report(exception); }
    }

    private void Report(Exception exception) { try { reportError?.Invoke(exception); } catch { } }
}
