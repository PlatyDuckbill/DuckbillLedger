using System.Collections.Immutable;
using System.Threading.Channels;
using DuckbillLedger.Core.Diagnostics;

namespace DuckbillLedger.Infrastructure.Diagnostics;

internal sealed class RetainerReceiveCheckHooks
{
    public Func<Task>? BeforeConsume { get; init; }
    public Action? BeforeContextPublish { get; init; }
}

/// <summary>512 admitted values including processing. Only managed diagnostic values cross threads.
/// Each run owns its data; an old accepted value can drain without entering a new run.</summary>
public sealed class RetainerReceivePipeline : IAsyncDisposable
{
    private sealed class Run
    {
        public long Accepted, Processed, Pending, Dropped, Stale, Invalid, Sequence, LastSequence, Reordered;
        public long EvictedGroups, EvictedRecords;
        public readonly long[] KindCounts = new long[5], EmptyCounts = new long[5], UnknownCounts = new long[5], OtherCounts = new long[5];
        public bool Accepting = true;
        public readonly object SnapshotGate = new();
        public readonly List<Group> Groups = [];
        public ImmutableArray<RetainerReceiveStep> Steps = []; public long OmittedSteps, LastOmitted;
        public RetainerReceiveSnapshot Snapshot = RetainerReceiveSnapshot.Empty;
    }
    private sealed class Group(long epoch, int alias, bool visible, RetainerReceiveValue first)
    {
        public readonly long Epoch = epoch;
        public readonly int Alias = alias;
        public readonly bool Visible = visible;
        public readonly RetainerReceiveValue First = first;
        public readonly HashSet<int> Slots = [];
        public long Count, Empty, Unknown, OtherThread, Last;
    }
    public sealed class Context
    {
        internal Context() { }
        internal object RunState = null!;
        internal long Epoch;
        internal int Alias;
        internal bool Visible;
        public int FrameworkThread { get; internal set; }
    }
    private readonly record struct Entry(Context Context, RetainerReceiveValue Value, long Sequence);
    private readonly Channel<Entry> queue;
    private readonly HashSet<int> containers;
    private readonly Task worker;
    private readonly int capacity;
    private readonly RetainerReceiveCheckHooks? checks;
    private readonly Dictionary<ulong, int> aliases = new(10);
    private Context? current;
    private Run? lastRun;
    private (int Alias, long Gil)[] listed = [];
    private long totalPending, epoch;
    private int stopped;

    public RetainerReceivePipeline(IEnumerable<int> containers, int capacity = 512) : this(containers, capacity, null) { }
    internal RetainerReceivePipeline(IEnumerable<int> containers, int capacity, RetainerReceiveCheckHooks? checks)
    {
        this.containers = containers.ToHashSet(); this.capacity = capacity; this.checks = checks;
        if (capacity is < 1 or > 512 || this.containers.Count is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(capacity));
        queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        worker = Task.Run(RunAsync);
    }
    public Context? Current => Volatile.Read(ref current);
    public bool Faulted => worker.IsFaulted;
    public RetainerReceiveSnapshot Snapshot => Volatile.Read(ref lastRun) is { } r ? Volatile.Read(ref r.Snapshot) : RetainerReceiveSnapshot.Empty;
    public bool IsRetainer(int container) => containers.Contains(container);
    public void Begin()
    {
        if (Volatile.Read(ref stopped) != 0) throw new ObjectDisposedException(nameof(RetainerReceivePipeline));
        Stop(); aliases.Clear(); epoch = 0; Volatile.Write(ref listed, []);
        var run = new Run(); Volatile.Write(ref lastRun, run);
        Volatile.Write(ref current, new Context { RunState = run });
        Publish(run);
    }
    // Called by the Framework controller only. IDs remain here, never in report DTOs.
    public void SetContext(ulong candidate, bool visible, int frameworkThread)
    {
        var prior = Current; if (prior is null) return;
        var alias = 0;
        if (candidate != 0 && !aliases.TryGetValue(candidate, out alias))
        {
            if (aliases.Count >= 10) { Interlocked.Increment(ref ((Run)prior.RunState).Invalid); candidate = 0; }
            else { alias = aliases.Count + 1; aliases.Add(candidate, alias); }
        }
        if (prior.Alias == alias && prior.Visible == visible && prior.FrameworkThread == frameworkThread) return;
        var next = new Context { RunState = prior.RunState, Epoch = ++epoch, Alias = alias, Visible = visible, FrameworkThread = frameworkThread };
        checks?.BeforeContextPublish?.Invoke();
        if (!ReferenceEquals(Interlocked.CompareExchange(ref current, next, prior), prior)) return;
        Admit(next, new(RetainerReceiveKind.Context, 0, -1, -1, false, true, false, true, System.Diagnostics.Stopwatch.GetTimestamp()));
    }
    // Called by the Framework controller after SetContext. The game lists the gil of every own retainer.
    public void SetListedGil(ReadOnlySpan<(ulong Id, long Gil)> retainers)
    {
        if (Current is null) return;
        var next = new (int, long)[Math.Min(retainers.Length, 10)];
        for (var i = 0; i < next.Length; i++) next[i] = (aliases.GetValueOrDefault(retainers[i].Id), retainers[i].Gil);
        if (!listed.AsSpan().SequenceEqual(next)) Volatile.Write(ref listed, next);
    }
    /// <summary>Which retainers have this amount in the list. Two retainers with the same gil are both named.</summary>
    public int GilOwners(long amount)
    {
        var known = Volatile.Read(ref listed); if (known.Length == 0) return RetainerReceiveStep.NotCompared;
        var result = 0; foreach (var (alias, gil) in known) if (gil == amount) result |= 1 << alias;
        return result;
    }
    public bool Admit(Context context, RetainerReceiveValue value)
    {
        var run = (Run)context.RunState;
        if (!ReferenceEquals(context, Current)) { Interlocked.Increment(ref run.Stale); return false; }
        if (value.Kind != RetainerReceiveKind.Context && (!containers.Contains(value.Container) || value.Slot is < 0 or >= 1000 ||
            value.MonotonicTicks < 0 || !Enum.IsDefined(value.Kind))) { Interlocked.Increment(ref run.Invalid); return false; }
        if (Interlocked.Increment(ref totalPending) > capacity)
        { Interlocked.Decrement(ref totalPending); Interlocked.Increment(ref run.Dropped); return false; }
        Interlocked.Increment(ref run.Pending);
        var entry = new Entry(context, value, Interlocked.Increment(ref run.Sequence));
        Interlocked.Increment(ref run.Accepted);
        if (queue.Writer.TryWrite(entry)) return true;
        Interlocked.Decrement(ref run.Accepted);
        Interlocked.Decrement(ref totalPending); Interlocked.Decrement(ref run.Pending); Interlocked.Increment(ref run.Dropped); return false;
    }
    public void Fault(Context? context)
    { if (context?.RunState is Run run) Interlocked.Increment(ref run.Invalid); }
    public void RefreshCounters() { if (Volatile.Read(ref lastRun) is { } run) Publish(run); }
    public void Stop()
    {
        var prior = Interlocked.Exchange(ref current, null);
        if (prior?.RunState is Run run) { Volatile.Write(ref run.Accepting, false); Publish(run); }
    }
    public async Task DrainAsync()
    {
        while (Interlocked.Read(ref totalPending) != 0) await Task.Delay(1).ConfigureAwait(false);
        if (Volatile.Read(ref lastRun) is { } run) Publish(run);
    }
    private async Task RunAsync()
    {
        if (checks?.BeforeConsume is { } pause) await pause().ConfigureAwait(false);
        await foreach (var entry in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var run = (Run)entry.Context.RunState;
            try
            {
                if (entry.Sequence < run.LastSequence) run.Reordered++;
                run.LastSequence = Math.Max(entry.Sequence, run.LastSequence);
                var c = entry.Context; var v = entry.Value; AddStep(run, c, v);
                var group = run.Groups.LastOrDefault(g => g.Epoch == c.Epoch && g.First.Kind == v.Kind &&
                    g.First.ContextId == v.ContextId && g.First.Container == v.Container && g.First.SymbolicTarget == v.SymbolicTarget);
                if (group is null)
                {
                    if (run.Groups.Count == 16)
                    { run.EvictedGroups++; run.EvictedRecords += run.Groups[0].Count; run.Groups.RemoveAt(0); }
                    group = new(c.Epoch, c.Alias, c.Visible, v); run.Groups.Add(group);
                }
                group.Count++; group.Last = v.MonotonicTicks;
                if (v.Slot >= 0) group.Slots.Add(v.Slot);
                if (v.Empty) group.Empty++;
                if (v.ValueUnknown) group.Unknown++;
                if (!v.OnFramework) group.OtherThread++;
            }
            catch { Interlocked.Increment(ref run.Invalid); }
            finally
            {
                var v = entry.Value; var kind = (int)v.Kind;
                run.KindCounts[kind]++;
                if (v.Empty) run.EmptyCounts[kind]++;
                if (v.ValueUnknown) run.UnknownCounts[kind]++;
                if (!v.OnFramework) run.OtherCounts[kind]++;
                Interlocked.Increment(ref run.Processed); Interlocked.Decrement(ref run.Pending);
                Publish(run, rowsChanged: true);
                Interlocked.Decrement(ref totalPending);
            }
        }
    }
    private static void AddStep(Run run, Context c, RetainerReceiveValue v)
    {
        var at = run.Steps.Length - 1;
        if (at < 0 || run.Steps[at].Epoch != c.Epoch)
        {
            if (at + 1 == RetainerReceiveStep.MaximumSteps) { if (run.LastOmitted != c.Epoch) { run.OmittedSteps++; run.LastOmitted = c.Epoch; } return; }
            run.Steps = run.Steps.Add(new(c.Epoch, c.Alias, c.Visible, v.MonotonicTicks, v.MonotonicTicks, 0, 0, [])); at++;
        }
        var step = run.Steps[at] with { LastMono = v.MonotonicTicks };
        if (v.Kind != RetainerReceiveKind.Context)
        {
            var parts = step.Parts; var last = parts.Length - 1;
            if (last >= 0 && parts[last] is var p && p.Kind == v.Kind && p.ContextId == v.ContextId && p.Container == v.Container && p.GilOwners == v.GilOwners)
                step = step with { Records = step.Records + 1, Parts = parts.SetItem(last, p with { Records = p.Records + 1 }) };
            else if (parts.Length < RetainerReceiveStep.MaximumParts)
                step = step with { Records = step.Records + 1, Parts = parts.Add(new(v.Kind, v.ContextId, v.Container, 1, v.GilOwners)) };
            else step = step with { Records = step.Records + 1, OmittedRecords = step.OmittedRecords + 1 };
        }
        run.Steps = run.Steps.SetItem(at, step);
    }
    private static void Publish(Run run, bool rowsChanged = false)
    {
        lock (run.SnapshotGate)
        {
            var old = run.Snapshot;
            var accepting = Volatile.Read(ref run.Accepting);
            // Counter-only publication must retain the same worker milestone as rows/totals.
            // Otherwise Stop could display Pending=0 before the last rows were published.
            var processed = rowsChanged ? Interlocked.Read(ref run.Processed) : old.Processed;
            var accepted = Interlocked.Read(ref run.Accepted); var pending = Math.Max(0, accepted - processed);
            var dropped = Interlocked.Read(ref run.Dropped); var stale = Interlocked.Read(ref run.Stale);
            var invalid = Interlocked.Read(ref run.Invalid); var reordered = rowsChanged ? Interlocked.Read(ref run.Reordered) : old.Reordered;
            var evictedGroups = rowsChanged ? Interlocked.Read(ref run.EvictedGroups) : old.EvictedGroups;
            var evictedRecords = rowsChanged ? Interlocked.Read(ref run.EvictedRecords) : old.EvictedRecords;
            if (!rowsChanged && old.Accepting == accepting && old.Accepted == accepted && old.Processed == processed &&
                old.Pending == pending && old.Dropped == dropped && old.Stale == stale && old.Invalid == invalid && old.Reordered == reordered &&
                old.EvictedGroups == evictedGroups && old.EvictedRecords == evictedRecords) return;
            var rows = old.Rows;
            // Only the worker passes rowsChanged; Stop/Drain never enumerate its mutable groups.
            if (rowsChanged) rows = run.Groups.Select(g => new RetainerReceiveRow(g.Epoch, g.Alias, g.Visible, g.First.Kind, g.First.ContextId,
                g.First.Container, g.Count, g.Slots.Count, g.Slots.Count == 0 ? -1 : g.Slots.Min(),
                g.Slots.Count == 0 ? -1 : g.Slots.Max(), g.Empty, g.Unknown, g.OtherThread, g.First.MonotonicTicks, g.Last, g.First.SymbolicTarget)).ToImmutableArray();
            var totals = old.Totals;
            if (rowsChanged) totals = Enumerable.Range(0, 5).Select(i => new RetainerReceiveTotal((RetainerReceiveKind)i,
                run.KindCounts[i], run.EmptyCounts[i], run.UnknownCounts[i], run.OtherCounts[i])).ToImmutableArray();
            Volatile.Write(ref run.Snapshot, new(accepting, accepted, processed, pending, dropped, stale, invalid, reordered, rows,
                evictedGroups, evictedRecords, totals, rowsChanged ? run.Steps : old.Steps, rowsChanged ? run.OmittedSteps : old.OmittedSteps));
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopped, 1) == 0) { Stop(); queue.Writer.TryComplete(); }
        await worker.ConfigureAwait(false);
    }
}
