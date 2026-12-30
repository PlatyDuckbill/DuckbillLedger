using System.Collections.Concurrent;
using DuckbillLedger.Core;
using DuckbillLedger.Infrastructure.Catalog;

internal static class NameScenarios
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var first = new AssetKey(AssetNamespace.Item, 42);
        var hq = new AssetKey(AssetNamespace.Item, 42, true);
        var collectable = new AssetKey(AssetNamespace.Item, 42, false, true, 900);
        var eventItem = new AssetKey(AssetNamespace.EventItem, 42);
        var calls = new ConcurrentDictionary<(AssetNamespace, uint), int>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = 0;
        await using var names = new AssetNameCache(async (asset, token) =>
        {
            calls.AddOrUpdate((asset.Namespace, asset.Id), 1, (_, value) => value + 1);
            if (asset == first) { entered.TrySetResult(); await release.Task.WaitAsync(token); }
            if (asset.Id == 100) throw new IOException("offline static-data failure");
            if (asset.Id == 101) return null;
            if (asset.Id == 102) return new string('x', 257);
            return asset.Namespace == AssetNamespace.EventItem ? "중요 아이템" : "  한국어\n이름  ";
        }, _ => { Interlocked.Increment(ref errors); throw new Exception("logger failure"); }, capacity: 4, pendingCapacity: 2);
        check(names.Display(first, "Item 42") == "Item 42", "Cold display waited for a static-data lookup.");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(names.Display(hq, "HQ fallback") == "HQ fallback" && names.Display(collectable, "Collectable fallback") == "Collectable fallback" && names.PendingCount == 1,
            "Quality variants duplicated queued base-name lookups.");
        names.Display(eventItem, "Event fallback");
        check(names.PendingCount == 2 && names.Display(new(AssetNamespace.Item, 43), "queue-full fallback") == "queue-full fallback" && names.PendingCount == 2,
            "Name queue overflow blocked display or escaped capacity.");
        release.SetResult(); await names.PendingOperation.WaitAsync(TimeSpan.FromSeconds(5));
        check(names.Display(first, "fallback") == "한국어 이름" && names.Display(hq, "fallback") == "한국어 이름" && names.Display(collectable, "fallback") == "한국어 이름",
            "Resolved Korean names or quality-name sharing failed.");
        check(names.Display(eventItem, "fallback") == "중요 아이템" && calls[(AssetNamespace.Item, 42)] == 1 && calls[(AssetNamespace.EventItem, 42)] == 1,
            "Same numeric IDs crossed namespaces or repeated lookup.");
        check(names.Display(first, "SYNTHETIC sample", synthetic: true) == "SYNTHETIC sample", "Resolved real name replaced a synthetic label.");
        var before = names.CachedCount;
        var resource = new AssetKey(AssetNamespace.ContentResource, 42, resourceScope: 9);
        check(names.Display(resource, "Scoped resource") == "Scoped resource" && names.Display(default, "unknown") == "unknown" && names.CachedCount == before && names.PendingCount == 0,
            "Unsupported namespace was looked up as an Item.");
        var unknown = new AssetKey(AssetNamespace.Item, 101);
        names.Display(unknown, "unknown"); await names.PendingOperation;
        check(names.Display(unknown, "unknown") == "unknown" && names.Display(unknown, "another fallback") == "another fallback" && calls[(AssetNamespace.Item, 101)] == 1,
            "Missing row lost caller fallback or retried every frame.");
        var failed = new AssetKey(AssetNamespace.Item, 100);
        names.Display(failed, "read failed"); await names.PendingOperation;
        check(names.Display(failed, "read failed") == "read failed" && errors == 1, "Static-data failure or logger failure escaped into display.");
        var longName = new AssetKey(AssetNamespace.Item, 102);
        names.Display(longName, "long fallback"); await names.PendingOperation;
        check(names.Display(longName, "long fallback") == "long fallback" && names.CachedCount == 4, "Oversized name or unbounded name cache.");
        names.Display(new(AssetNamespace.Item, 43), "fallback"); await names.PendingOperation;
        check(names.CachedCount == 4 && names.PendingCount == 0, "Cache eviction failed to bound retained names.");
        await names.DisposeAsync();
        check(names.Display(first, "stopped fallback") == "stopped fallback" && names.PendingCount == 0, "Stopped cache accepted display work.");

        var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cancelled = new AssetNameCache(async (_, token) =>
        { cancelEntered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return "never"; });
        cancelled.Display(first, "cancel fallback"); await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = cancelled.PendingOperation;
        await cancelled.DisposeAsync(); await pending;
        check(cancelled.PendingCount == 0 && cancelled.Display(first, "cancel fallback") == "cancel fallback", "Unload failed to cancel static-name work and release waiters.");
        Console.WriteLine("Static item-name lookup, fallback and bounded lifecycle checks passed.");
    }
}
