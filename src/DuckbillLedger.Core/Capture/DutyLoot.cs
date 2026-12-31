using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>What the game says about one coffer. Items is what it lists in it, without amounts. Map: a treasure map led to it.</summary>
public readonly record struct CofferView(ulong Id, int State, bool Open, ImmutableArray<AssetKey> Items, bool Map = false);

/// <summary>What the coffers of the present duty or area held: the items of the loot list, and the items of an opened coffer. An item that
/// is received and was one of them came from a coffer. One that is received when the duty is completed, and was not, is kept as that.
/// Outside duties a coffer counts for a few seconds after it was opened, or for minutes when a treasure map led to it or its items were put on the loot list.
/// The message can come a moment before the coffer or the completion is seen, so it waits for half a second.
/// It also keeps the numbers of messages that name an item, never their text or the item, for the report the user can copy.</summary>
public sealed class DutyLoot(long ticksPerSecond)
{
    public const uint ListMessage = 1254;
    private const int MaximumSteps = 90, MaximumListed = 256;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    /// <summary>Seconds in which the items of a coffer outside duties can still arrive.</summary>
    public const int FieldWindow = 3, FieldLongest = 300;
    private readonly Dictionary<AssetKey, long> listed = [];
    private readonly Dictionary<ulong, (int State, bool Open, int Count, List<AssetKey> Known, List<AssetKey> Left, bool Map, long Since, long Opened)> coffers = [];
    private readonly List<(CauseLog Log, bool Busy)> held = [];
    private readonly List<(string Kind, int Count, long Ticks)> steps = [];
    // The number of a stay in a duty, or an area outside duties as a negative number.
    private long stay, begun;
    private long? finished;
    private bool started;

    public void Reset() { listed.Clear(); coffers.Clear(); held.Clear(); steps.Clear(); stay = 0; started = false; finished = null; }

    public bool Inside => stay > 0;
    public bool Waiting => held.Count > 0;
    /// <summary>Outside duties since the plugin started.</summary>
    public int FieldCoffers { get; private set; }
    public int FieldItems { get; private set; }
    private static long Stay(CapturePlace place) => place.Entered > 0 ? place.Entered : place.Duty == 0 ? -place.Territory : 0;

    /// <summary>Called with every read. The last duty stays in the report until another one begins.</summary>
    public void Here(CapturePlace? place, bool underway, long ticks)
    {
        if (place is not { } here) return;
        if (Stay(here) != stay)
        {
            listed.Clear(); coffers.Clear(); stay = Stay(here); started = false; finished = null;
            if (stay > 0) { steps.Clear(); begun = ticks; }
        }
        if (stay <= 0 || underway == started) return;
        started = underway; Add(started ? "S" : "E", ticks);
    }

    public void Message(uint id, long ticks) { if (stay > 0) Add(id.ToString(CultureInfo.InvariantCulture), ticks); }
    public void Changed(long ticks) { if (stay > 0) Add("Q", ticks); }

    /// <summary>The game said that the duty is completed. A wipe or leaving does not say it.</summary>
    public void Finished(long ticks) { if (stay <= 0) return; finished ??= ticks; Add("F", ticks); }

    public void Coffers(ImmutableArray<CofferView> views, long ticks)
    {
        if (stay == 0) return;
        foreach (var view in views)
        {
            if (!coffers.TryGetValue(view.Id, out var had)) { if (coffers.Count >= MaximumListed) continue; had = (-1, false, -1, [], [], false, ticks, 0); }
            var changed = had.State != view.State || had.Count != view.Items.Length || had.Open != view.Open;
            if (view.Open && had.Opened == 0) { had.Opened = ticks; if (stay < 0) FieldCoffers++; }
            if (stay > 0 && (had.State != view.State || had.Count != view.Items.Length)) Add(string.Create(CultureInfo.InvariantCulture, $"C{view.State}n{view.Items.Length}"), ticks);
            // A closed coffer gave nothing. The same item can be in it twice.
            if (view.Open) foreach (var group in view.Items.GroupBy(item => item))
                for (var i = had.Known.Count(item => item == group.Key); i < group.Count(); i++) { had.Known.Add(group.Key); had.Left.Add(group.Key); }
            coffers[view.Id] = (view.State, view.Open, view.Items.Length, had.Known, had.Left, view.Map, changed ? ticks : had.Since, had.Opened);
        }
        // An area can be left hours later, so what was opened there is not kept as long as in a duty.
        if (stay > 0) return;
        foreach (var old in coffers.Where(row => row.Value.Opened > 0 && ticks - row.Value.Opened > FieldLongest * frequency).Select(row => row.Key).ToArray())
            if (!views.Any(view => view.Id == old)) coffers.Remove(old);
        if (!coffers.Values.Any(coffer => Lasting(coffer.Opened, ticks))) listed.Clear();
    }

    private bool Lasting(long opened, long ticks) => opened > 0 && ticks - opened <= FieldLongest * frequency;

    /// <param name="busy">The character talked, gathered, crafted or traded. An enemy that fell beside it gave nothing then.</param>
    public void Hold(CauseLog log, bool busy = false) => held.Add((log, busy));

    /// <summary>The messages that waited long enough, or all of them when the place is about to be left, each with what is known by then.</summary>
    /// <param name="fallen">Whether an enemy of the own party fell just before this moment.</param>
    public ImmutableArray<CauseLog> Release(long ticks, bool all = false, Func<long, bool>? fallen = null)
    {
        var ready = ImmutableArray.CreateBuilder<CauseLog>();
        while (held.Count > 0 && (all || ticks - held[0].Log.MonotonicTicks >= frequency / 2))
        {
            var (log, busy) = held[0]; held.RemoveAt(0); var here = log.Place is { } place && stay != 0 && Stay(place) == stay;
            if (here && stay < 0 && CauseLogContracts.Gathered(log.LogId)) { ready.Add(log); continue; }
            var coffer = here && Take(log.Asset, log.Quantity, log.MonotonicTicks); var drop = here && stay < 0 && !coffer && !busy && fallen?.Invoke(log.MonotonicTicks) == true;
            if (stay < 0 && (coffer || drop)) FieldItems++;
            ready.Add(log with { Loot = coffer, Finish = here && !coffer && finished is { } end && Math.Abs(log.MonotonicTicks - end) <= frequency / 2, Drop = drop });
        }
        return ready.ToImmutable();
    }

    public void Listed(AssetKey asset, long count)
    {
        if (stay == 0 || count is <= 0 or > int.MaxValue || !asset.IsValid || listed.Count >= MaximumListed && !listed.ContainsKey(asset)) return;
        listed[asset] = Math.Min(int.MaxValue, listed.GetValueOrDefault(asset) + count);
    }

    /// <summary>Also called when another player received it, so that one listed item is used once.</summary>
    public bool Take(AssetKey asset, long count, long ticks = 0)
    {
        if (stay == 0 || count <= 0) return false;
        // Both can name the same item, and it is still one. Outside duties the list alone does not say that there was a coffer.
        var left = listed.GetValueOrDefault(asset); var known = left >= count && (stay > 0 || coffers.Values.Any(coffer => Lasting(coffer.Opened, ticks)));
        if (known) { if (left == count) listed.Remove(asset); else listed[asset] = left - count; }
        foreach (var coffer in coffers.Values) if ((stay > 0 || known || Near(coffer.Map, coffer.Since, coffer.Opened, ticks)) && coffer.Left.Remove(asset)) return true;
        return known;
    }
    private bool Near(bool map, long since, long opened, long ticks) => opened > 0 && (map ? Lasting(opened, ticks) : Math.Abs(ticks - since) <= FieldWindow * frequency);

    /// <summary>Seconds since the duty was entered. S and E: it began and ended. F: it was completed. Q: a quantity changed. C: a coffer, its state and how many items it lists.</summary>
    public string Steps => string.Join(' ', steps.Select(step => string.Create(CultureInfo.InvariantCulture, $"{step.Kind}{(step.Count > 1 ? "x" + step.Count : "")}@{(step.Ticks - begun) / (double)frequency:0.0}")));

    private void Add(string kind, long ticks)
    {
        if (steps.Count > 0 && steps[^1] is var last && last.Kind == kind && ticks - last.Ticks < frequency) { steps[^1] = last with { Count = last.Count + 1 }; return; }
        if (steps.Count >= MaximumSteps) steps.RemoveAt(0);
        steps.Add((kind, 1, ticks));
    }
}
