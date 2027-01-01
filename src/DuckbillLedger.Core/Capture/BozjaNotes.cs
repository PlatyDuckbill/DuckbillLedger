using System.Collections.Immutable;

namespace DuckbillLedger.Core.Capture;

/// <summary>How many of one lost action are in one place.</summary>
public readonly record struct LostCount(uint Action, int Count)
{
    public const int Most = 9999;
    public bool IsValid => Action > 0 && Count is > 0 and <= Most;
}

/// <summary>The name of a lost action and the kind the game lists it under.</summary>
public sealed record LostFindName(uint Action, string Name, uint Kind, string KindName, int Order);

/// <summary>One read. A part that the game does not have yet is null or default, never zero. Open: the window of the cache is open, so its list is from now.
/// Listed: the carried ones come from that window as well and not from the state of the area.</summary>
public sealed record BozjaReading(uint? Mettle, uint Needed, ImmutableArray<LostCount> Stored, ImmutableArray<LostCount> Carried, bool Open = false, bool Listed = false)
{
    public static BozjaReading None { get; } = new(null, 0, default, default);
    public bool IsNone => Mettle is null && Stored.IsDefault && Carried.IsDefault;
}

/// <summary>What was last seen in Bozja. No income, expense or ledger record is made from it.</summary>
public sealed record BozjaNotes(uint? Mettle, uint Needed, DateTimeOffset? MettleAt, ImmutableArray<LostCount> Stored, DateTimeOffset? StoredAt, ImmutableArray<LostCount> Carried, DateTimeOffset? CarriedAt)
{
    public const int Maximum = 256;
    public static BozjaNotes Empty { get; } = new(null, 0, null, [], null, [], null);
    public bool IsValid => Mettle is null == MettleAt is null && Good(Stored, StoredAt) && Good(Carried, CarriedAt);
    public DateTimeOffset? FindsAt => Later(StoredAt, CarriedAt);
    public DateTimeOffset? LastAt => Later(MettleAt, FindsAt);
    /// <summary>How many different lost actions there are in both places.</summary>
    public int Kinds => Stored.Concat(Carried).Select(row => row.Action).Distinct().Count();
    private static DateTimeOffset? Later(DateTimeOffset? one, DateTimeOffset? two) => one > two || two is null ? one : two;
    private static bool Good(ImmutableArray<LostCount> rows, DateTimeOffset? at) => !rows.IsDefault && rows.Length <= Maximum && (at is not null || rows.IsEmpty) && rows.All(row => row.IsValid) && rows.Select(row => row.Action).Distinct().Count() == rows.Length;

    /// <summary>The list of the cache window. A number that is no lost action is left out, because the game's list may have places for other things.
    /// A list without any is unknown, because it looks the same before the game has loaded it.</summary>
    public static ImmutableArray<LostCount> List(IEnumerable<(int Action, int Count)> rows, IReadOnlyDictionary<uint, uint> known)
    {
        var all = new SortedDictionary<uint, int>();
        foreach (var (action, count) in rows)
        {
            if (action <= 0 || count == 0 || !known.TryGetValue((uint)action, out var id)) continue;
            if (count is < 0 or > LostCount.Most || all.TryGetValue(id, out var old) && old != count) return default;
            all[id] = count;
        }
        return all.Count is 0 or > Maximum ? default : [.. all.Select(row => new LostCount(row.Key, row.Value))];
    }

    /// <summary>The state of the area has one place for each carried lost action, with its row in the game's list. It is there as soon as the area is, so no row means none.</summary>
    public static ImmutableArray<LostCount> Places(ReadOnlySpan<byte> places, IReadOnlyDictionary<uint, uint> known)
    {
        var all = new SortedDictionary<uint, int>();
        foreach (var row in places) if (row != 0) { if (!known.TryGetValue(row, out var id)) return default; all[id] = all.GetValueOrDefault(id) + 1; }
        return [.. all.Select(row => new LostCount(row.Key, row.Value))];
    }
}

/// <summary>A value counts when two reads in a row agree. The game may keep the list of the character before, so that one is not believed until it changes.</summary>
public sealed class BozjaTracker
{
    private BozjaReading last = BozjaReading.None;
    private ImmutableArray<LostCount> seen, others;
    private bool mettleNew = true, storedNew = true, carriedNew = true;
    public BozjaNotes Notes { get; private set; } = BozjaNotes.Empty;

    /// <summary>Another character begins with what was saved for it.</summary>
    public void Begin() { others = seen; seen = default; Notes = BozjaNotes.Empty; Reset(); }
    public void Load(BozjaNotes notes) { if (!notes.IsValid) throw new ArgumentException("Invalid notes."); Notes = notes; }
    /// <summary>The area was left. What was seen stays.</summary>
    public void Reset() { last = BozjaReading.None; mettleNew = storedNew = carriedNew = true; }

    /// <returns>Whether there is something to save.</returns>
    public bool Observe(BozjaReading reading, DateTimeOffset at)
    {
        var before = last; last = reading; var old = Notes;
        if (reading.Mettle is { } mettle && before.Mettle == mettle && before.Needed == reading.Needed)
        {
            if (mettleNew || Notes.Mettle != mettle || Notes.Needed != reading.Needed) Notes = Notes with { Mettle = mettle, Needed = reading.Needed, MettleAt = at };
            mettleNew = false;
        }
        var foreign = Same(reading.Stored, others);
        if (Same(reading.Stored, before.Stored) && !foreign)
        {
            others = default; seen = reading.Stored;
            // While the window is closed the list can be old, so the same list does not get a new time.
            if (storedNew && reading.Open || Notes.StoredAt is null || !Same(Notes.Stored, reading.Stored)) { Notes = Notes with { Stored = reading.Stored, StoredAt = at }; storedNew = !reading.Open; }
        }
        if (Same(reading.Carried, before.Carried) && reading.Listed == before.Listed && !(reading.Listed && foreign))
        {
            if (carriedNew && (reading.Open || !reading.Listed) || Notes.CarriedAt is null || !Same(Notes.Carried, reading.Carried)) { Notes = Notes with { Carried = reading.Carried, CarriedAt = at }; carriedNew = false; }
        }
        return !ReferenceEquals(old, Notes);
    }

    private static bool Same(ImmutableArray<LostCount> one, ImmutableArray<LostCount> two) => !one.IsDefault && !two.IsDefault && one.AsSpan().SequenceEqual(two.AsSpan());
}
