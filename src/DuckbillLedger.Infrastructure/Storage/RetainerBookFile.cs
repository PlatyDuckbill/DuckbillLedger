using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Inventory;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Infrastructure.Storage;

/// <summary>One small file beside the ledger of a character. The ledger's own format and its backups do not change.</summary>
public static class RetainerBookFile
{
    public const int Version = 1, MaximumBytes = 4 * 1024 * 1024;
    private sealed record Row(int Part, string Asset, long Quantity);
    private sealed record Entry(string Id, string Name, long Gil, DateTimeOffset GilAt, DateTimeOffset? ItemsAt, Row[] Items);
    private sealed record Seen(string Id, long Gil, int Selling, long Moved, DateTimeOffset At);
    private sealed record Market(Seen[] Seen, long Notified, int Notifications);
    // Market is missing in files of older versions.
    private sealed record Content(int Version, Entry[] Retainers, Market? Market = null);

    public static string PathFor(string databasePath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "retainers.json");

    /// <summary>No file means that no retainer was seen yet. An unreadable file is an error, not an empty state.</summary>
    public static RetainerBook Read(string databasePath)
    {
        var path = PathFor(databasePath);
        if (!File.Exists(path)) return RetainerBook.Empty;
        try
        {
            if (new FileInfo(path).Length > MaximumBytes) throw new InvalidDataException("The retainer file is too large.");
            var content = JsonSerializer.Deserialize<Content>(File.ReadAllText(path));
            if (content is not { Version: Version, Retainers: not null }) throw new InvalidDataException("The retainer file has an unknown version.");
            var book = new RetainerBook([.. content.Retainers.Select(r => new RetainerStock(ulong.Parse(r.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture), r.Name, r.Gil, r.GilAt,
                [.. r.Items.Select(i => new RetainerItem((RetainerPart)i.Part, LedgerKeys.ParseAsset(i.Asset), i.Quantity))], r.ItemsAt))])
            {
                Sales = content.Market is not { } market ? RetainerSales.Empty : new([.. market.Seen.Select(r => new RetainerSeen(ulong.Parse(r.Id, NumberStyles.HexNumber, CultureInfo.InvariantCulture), r.Gil, r.Selling, r.Moved, r.At))], market.Notified, market.Notifications)
            };
            return book.IsValid ? book : throw new InvalidDataException("The retainer file has impossible values.");
        }
        catch (Exception exception) when (exception is JsonException or FormatException or OverflowException or IndexOutOfRangeException or NullReferenceException or ArgumentException)
        { throw new InvalidDataException("The retainer file cannot be read.", exception); }
    }

    public static void Write(string databasePath, RetainerBook book)
    {
        if (!book.IsValid) throw new ArgumentException("Invalid retainers.", nameof(book));
        var path = PathFor(databasePath); var temporary = path + ".tmp";
        var content = new Content(Version, [.. book.Retainers.Select(r => new Entry(r.Id.ToString("x16", CultureInfo.InvariantCulture), r.Name, r.Gil, r.GilAt, r.ItemsAt,
            [.. r.Items.Select(i => new Row((int)i.Part, LedgerKeys.Asset(i.Asset), i.Quantity))]))],
            new([.. book.Sales.Seen.Select(r => new Seen(r.Id.ToString("x16", CultureInfo.InvariantCulture), r.Gil, r.Selling, r.Moved, r.At))], book.Sales.Notified, book.Sales.Notifications));
        // A stop in the middle leaves the previous file whole.
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, content); stream.Flush(true); }
        File.Move(temporary, path, true);
    }
}

public sealed record SavedRetainers(string DatabasePath, RetainerBook Book);

/// <summary>Follows the retainers of the character that is being recorded. Reading and writing the file never happens on the caller's thread.</summary>
public sealed class RetainerKeeper(Action<Exception>? reportError = null)
{
    private readonly object gate = new();
    private readonly RetainerBookTracker tracker = new();
    private string? path;
    private bool loaded, damaged, saving;
    private RetainerBook? waiting;
    // What happened before the file was read. It is added to what the file says.
    private readonly List<Action> early = [];
    private Task work = Task.CompletedTask;

    public SavedRetainers? Current { get { lock (gate) return loaded ? new(path!, tracker.Book) : null; } }
    /// <summary>The retainer whose containers are proven to be open, or zero.</summary>
    public ulong Owner { get { lock (gate) return loaded ? tracker.Owner : 0; } }
    public Task Pending { get { lock (gate) return work; } }

    public void Open(string databasePath)
    {
        lock (gate)
        {
            if (string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase)) return;
            path = databasePath; loaded = damaged = false; early.Clear(); tracker.Load(RetainerBook.Empty);
            // Joins the last save, so that returning to a character reads what was just written.
            work = After(work, () => Load(databasePath));
        }
    }

    public void Reset() { lock (gate) tracker.Reset(); }

    /// <returns>A sale that no notification told about.</returns>
    public MarketAbsence? Observe(string databasePath, RetainerReading reading, DateTimeOffset at)
    {
        lock (gate)
        {
            if (!loaded || !string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase) || !tracker.Observe(reading, at)) return null;
            Keep(databasePath); return tracker.Sale;
        }
    }

    /// <summary>A saved sale notification. Its gil is expected in the next list.</summary>
    public void Told(string databasePath, long received) => Change(databasePath, () => tracker.Told(received));
    /// <summary>Gil that the character gave to a retainer, or took when below zero.</summary>
    public void Move(string databasePath, ulong retainer, long given) => Change(databasePath, () => tracker.Move(retainer, given));

    private void Change(string databasePath, Action change)
    {
        lock (gate)
        {
            if (!string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase)) return;
            if (!loaded) { early.Add(change); return; }
            change(); Keep(databasePath);
        }
    }

    private void Keep(string databasePath)
    {
        waiting = tracker.Book;
        if (saving) return;
        saving = true; work = After(work, () => Save(databasePath));
    }

    private static async Task After(Task before, Action next) { await before.ConfigureAwait(false); await Task.Run(next).ConfigureAwait(false); }

    private void Load(string databasePath)
    {
        var book = RetainerBook.Empty; var bad = false;
        try { book = RetainerBookFile.Read(databasePath); }
        catch (Exception exception) { bad = true; Report(exception); }
        lock (gate)
        {
            if (!string.Equals(path, databasePath, StringComparison.OrdinalIgnoreCase)) return;
            tracker.Load(book); damaged = bad; loaded = true;
            if (early.Count == 0) return;
            foreach (var change in early) change();
            early.Clear(); Keep(databasePath);
        }
    }

    private void Save(string databasePath)
    {
        RetainerBook? book; bool keepOld;
        lock (gate) { book = waiting; waiting = null; saving = false; keepOld = damaged; damaged = false; }
        if (book is null) return;
        try
        {
            var file = RetainerBookFile.PathFor(databasePath);
            if (keepOld && File.Exists(file)) File.Move(file, file + ".unreadable", true);
            RetainerBookFile.Write(databasePath, book);
        }
        catch (Exception exception) { Report(exception); }
    }

    private void Report(Exception exception) { try { reportError?.Invoke(exception); } catch { } }
}
