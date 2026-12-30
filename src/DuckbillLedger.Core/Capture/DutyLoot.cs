using System.Collections.Immutable;
using System.Globalization;
using DuckbillLedger.Core.Ledger;

namespace DuckbillLedger.Core.Capture;

/// <summary>What the game says about one coffer. Items is what it lists in it, without amounts.</summary>
public readonly record struct CofferView(ulong Id, int State, bool Open, ImmutableArray<AssetKey> Items);

/// <summary>What the coffers of the present duty held: the items of the loot list, and the items of an opened coffer. An item that
/// is received and was one of them came from a coffer. One that is received when the duty is completed, and was not, is kept as that.
/// The message can come a moment before the coffer or the completion is seen, so it waits for half a second.
/// It also keeps the numbers of messages that name an item, never their text or the item, for the report the user can copy.</summary>
public sealed class DutyLoot(long ticksPerSecond)
{
    public const uint ListMessage = 1254;
    private const int MaximumSteps = 90, MaximumListed = 256;
    private readonly long frequency = ticksPerSecond > 0 ? ticksPerSecond : throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
    private readonly Dictionary<AssetKey, long> listed = [];
    private readonly Dictionary<ulong, (int State, bool Open, int Count, List<AssetKey> Known, List<AssetKey> Left)> coffers = [];
    private readonly List<CauseLog> held = [];
    private readonly List<(string Kind, int Count, long Ticks)> steps = [];
    private long stay, begun;
    private long? finished;
    private bool started;

    public void Reset() { listed.Clear(); coffers.Clear(); held.Clear(); steps.Clear(); stay = 0; started = false; finished = null; }

    public bool Inside => stay > 0;
    public bool Waiting => held.Count > 0;

    /// <summary>Called with every read. The last duty stays in the report until another one begins.</summary>
    public void Here(CapturePlace? place, bool underway, long ticks)
    {
        if (place is not { } here) return;
        if (here.Entered != stay)
        {
            listed.Clear(); coffers.Clear(); stay = here.Entered; started = false; finished = null;
            if (stay > 0) { steps.Clear(); begun = ticks; }
        }
        if (stay == 0 || underway == started) return;
        started = underway; Add(started ? "S" : "E", ticks);
    }

    public void Message(uint id, long ticks) { if (stay > 0) Add(id.ToString(CultureInfo.InvariantCulture), ticks); }
    public void Changed(long ticks) { if (stay > 0) Add("Q", ticks); }

    /// <summary>The game said that the duty is completed. A wipe or leaving does not say it.</summary>
    public void Finished(long ticks) { if (stay == 0) return; finished ??= ticks; Add("F", ticks); }

    public void Coffers(ImmutableArray<CofferView> views, long ticks)
    {
        if (stay == 0) return;
        foreach (var view in views)
        {
            if (!coffers.TryGetValue(view.Id, out var had)) { if (coffers.Count >= MaximumListed) continue; had = (-1, false, -1, [], []); }
            if (had.State != view.State || had.Count != view.Items.Length) Add(string.Create(CultureInfo.InvariantCulture, $"C{view.State}n{view.Items.Length}"), ticks);
            // A closed coffer gave nothing. The same item can be in it twice.
            if (view.Open) foreach (var group in view.Items.GroupBy(item => item))
                for (var i = had.Known.Count(item => item == group.Key); i < group.Count(); i++) { had.Known.Add(group.Key); had.Left.Add(group.Key); }
            coffers[view.Id] = (view.State, view.Open, view.Items.Length, had.Known, had.Left);
        }
    }

    public void Hold(CauseLog log) => held.Add(log);

    /// <summary>The messages that waited long enough, or all of them when the place is about to be left, each with what is known by then.</summary>
    public ImmutableArray<CauseLog> Release(long ticks, bool all = false)
    {
        var ready = ImmutableArray.CreateBuilder<CauseLog>();
        while (held.Count > 0 && (all || ticks - held[0].MonotonicTicks >= frequency / 2))
        {
            var log = held[0]; held.RemoveAt(0); var here = log.Place is { Duty: > 0 } place && place.Entered == stay;
            var coffer = here && Take(log.Asset, log.Quantity);
            ready.Add(log with { Loot = coffer, Finish = here && !coffer && finished is { } end && Math.Abs(log.MonotonicTicks - end) <= frequency / 2 });
        }
        return ready.ToImmutable();
    }

    public void Listed(AssetKey asset, long count)
    {
        if (stay == 0 || count is <= 0 or > int.MaxValue || !asset.IsValid || listed.Count >= MaximumListed && !listed.ContainsKey(asset)) return;
        listed[asset] = Math.Min(int.MaxValue, listed.GetValueOrDefault(asset) + count);
    }

    /// <summary>Also called when another player received it, so that one listed item is used once.</summary>
    public bool Take(AssetKey asset, long count)
    {
        if (stay == 0 || count <= 0) return false;
        // Both can name the same item, and it is still one.
        var left = listed.GetValueOrDefault(asset); var known = left >= count;
        if (known) { if (left == count) listed.Remove(asset); else listed[asset] = left - count; }
        foreach (var coffer in coffers.Values) if (coffer.Left.Remove(asset)) return true;
        return known;
    }

    /// <summary>Seconds since the duty was entered. S and E: it began and ended. F: it was completed. Q: a quantity changed. C: a coffer, its state and how many items it lists.</summary>
    public string Steps => string.Join(' ', steps.Select(step => string.Create(CultureInfo.InvariantCulture, $"{step.Kind}{(step.Count > 1 ? "x" + step.Count : "")}@{(step.Ticks - begun) / (double)frequency:0.0}")));

    private void Add(string kind, long ticks)
    {
        if (steps.Count > 0 && steps[^1] is var last && last.Kind == kind && ticks - last.Ticks < frequency) { steps[^1] = last with { Count = last.Count + 1 }; return; }
        if (steps.Count >= MaximumSteps) steps.RemoveAt(0);
        steps.Add((kind, 1, ticks));
    }
}
