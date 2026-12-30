using System.Threading.Channels;
using DuckbillLedger.Core;

namespace DuckbillLedger.Infrastructure.Catalog;

/// <summary>Non-blocking display lookup. One worker reads static data; callers see their saved
/// fallback until a name is ready. Quality variants share a base name, ID namespaces never do.</summary>
public sealed class AssetNameCache : IAsyncDisposable
{
    private readonly record struct Key(AssetNamespace Namespace, uint Id);
    private readonly object gate = new();
    private readonly Func<AssetKey, CancellationToken, ValueTask<string?>> lookup;
    private readonly Action<Exception>? reportError;
    private readonly Dictionary<Key, string?> names = [];
    private readonly Queue<Key> order = [];
    private readonly Dictionary<Key, TaskCompletionSource<string?>> pending = [];
    private readonly Channel<Key> queue;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly int capacity, pendingCapacity;
    private TaskCompletionSource idle = Completed();
    private bool stopped, errorReported;

    public AssetNameCache(Func<AssetKey, CancellationToken, ValueTask<string?>> lookup,
        Action<Exception>? reportError = null, int capacity = 4096, int pendingCapacity = 512)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        if (capacity is < 1 or > 65_536 || pendingCapacity is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(capacity));
        this.lookup = lookup; this.reportError = reportError;
        this.capacity = capacity; this.pendingCapacity = pendingCapacity;
        queue = Channel.CreateBounded<Key>(new BoundedChannelOptions(pendingCapacity)
        { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
        worker = Task.Run(RunAsync);
    }

    public string Display(AssetKey asset, string savedName, bool synthetic = false)
    {
        if (synthetic || !asset.IsValid || asset.Namespace is not (AssetNamespace.Item or AssetNamespace.EventItem)) return savedName;
        var key = new Key(asset.Namespace, asset.Id);
        lock (gate)
        {
            if (stopped) return savedName;
            if (names.TryGetValue(key, out var name)) return name ?? savedName;
            if (pending.ContainsKey(key) || pending.Count >= pendingCapacity) return savedName;
            if (pending.Count == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(key, new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!queue.Writer.TryWrite(key)) { pending.Remove(key); if (pending.Count == 0) idle.TrySetResult(); }
            return savedName;
        }
    }

    public Task PendingOperation { get { lock (gate) return idle.Task; } }
    public int CachedCount { get { lock (gate) return names.Count; } }
    public int PendingCount { get { lock (gate) return pending.Count; } }

    /// <summary>For managed background preparation only. Shares the bounded display queue;
    /// cancelling one waiter does not cancel another display's static-data lookup.</summary>
    public async ValueTask<string> ResolveAsync(AssetKey asset, string savedName, bool synthetic = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (synthetic || !asset.IsValid || asset.Namespace is not (AssetNamespace.Item or AssetNamespace.EventItem)) return savedName;
        var key = new Key(asset.Namespace, asset.Id);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Display(asset, savedName);
            Task<string?>? result;
            Task available;
            lock (gate)
            {
                if (stopped) return savedName;
                if (names.TryGetValue(key, out var cached)) return cached ?? savedName;
                result = pending.TryGetValue(key, out var request) ? request.Task : null;
                available = idle.Task;
            }
            if (result is not null) return await result.WaitAsync(token).ConfigureAwait(false) ?? savedName;
            // Full queue: wait for owned work rather than spinning or growing another queue.
            await available.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private async Task RunAsync()
    {
        try
        {
            await foreach (var key in queue.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                string? name = null;
                try
                {
                    name = await lookup(new(key.Namespace, key.Id), stop.Token).ConfigureAwait(false);
                    if (name is not null)
                    {
                        name = string.Concat(name.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
                        if (name.Length is 0 or > 256) name = null;
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception exception)
                {
                    if (!errorReported) { errorReported = true; try { reportError?.Invoke(exception); } catch { } }
                }
                lock (gate)
                {
                    pending.Remove(key, out var request);
                    if (!stopped)
                    {
                        if (names.Count >= capacity) names.Remove(order.Dequeue());
                        names.Add(key, name); order.Enqueue(key);
                    }
                    request?.TrySetResult(name);
                    if (pending.Count == 0) idle.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { lock (gate) { foreach (var request in pending.Values) request.TrySetResult(null); pending.Clear(); idle.TrySetResult(); } }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (!stopped) { stopped = true; queue.Writer.TryComplete(); stop.Cancel(); names.Clear(); order.Clear(); }
        }
        await worker.ConfigureAwait(false);
    }

    private static TaskCompletionSource Completed()
    { var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); result.SetResult(); return result; }
}
