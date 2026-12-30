using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Catalog;

internal static class AssetBrowsingScenarios
{
    private static AssetHoldingTotal Holding(uint id, string? name = null, long? quantity = 1, bool hq = false, AssetNamespace kind = AssetNamespace.Item) =>
        new(new(kind, id, hq), name ?? "Saved " + id, false, quantity, quantity is null, []);

    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var calls = 0;
        await using var names = new AssetNameCache((asset, _) => { Interlocked.Increment(ref calls); return ValueTask.FromResult<string?>("LiveName " + asset.Id); });
        var browser = new SavedAssetBrowser(names);
        try
        {
            var source = Enumerable.Range(1, 605).Select(i => Holding((uint)i, i == 601 ? "합성 전용" : i == 42 ? "Alpha potion" : null, i == 1 ? 0 : 1))
                .Concat([Holding(42, "Alpha potion", hq: true), Holding(42, "Event", kind: AssetNamespace.EventItem), Holding(606, "Unknown last value", null)]).ToImmutableArray();
            browser.SetSource("offline-a", source, true); await browser.PendingOperation;
            check(browser.State is { Total: 608, Matched: 608, Page: 0, Busy: false, Error: null } && browser.State.Items.Length == 200 && calls == 0,
                "Offline asset preparation queried game names or truncated total counts.");
            var seen = new HashSet<AssetKey>();
            for (var i = 0; i < 4; i++)
            {
                check(browser.State.Page == i && browser.State.Items.All(a => seen.Add(a.Holding.Asset)), "Asset pages overlap or reorder.");
                if (i != 3) { browser.Move(1); await browser.PendingOperation; }
            }
            check(browser.State.Items.Length == 8 && seen.SetEquals(source.Select(h => h.Asset)), "Asset pages omitted values beyond the old200 limit.");
            browser.Move(1); await browser.PendingOperation;
            check(browser.State.Page == 3, "Asset paging escaped the final page.");
            browser.Search("  전용  "); await browser.PendingOperation;
            check(browser.State.Items.Single().Holding.Asset.Id == 601 && browser.State.Search == "전용", "Korean substring search or trim failed.");
            browser.Search("ALPHA"); await browser.PendingOperation;
            check(browser.State.Matched == 2 && browser.State.Items.Count(h => h.Holding.Asset.IsHq) == 1, "Case-insensitive names merged quality variants.");
            browser.Search("42"); await browser.PendingOperation;
            check(browser.State.Matched == 3 && browser.State.Items.Select(h => h.Holding.Asset).Distinct().Count() == 3,
                "Exact numeric ID search merged HQ/namespaces or became a substring search.");
            browser.Search("001"); await browser.PendingOperation;
            check(browser.State.Items.Single().Holding.KnownQuantity == 0, "Known zero disappeared or numeric search inferred another quantity.");
            browser.Search("606"); await browser.PendingOperation;
            check(browser.State.Items.Single().Holding.KnownQuantity is null && browser.State.Items.Single().Holding.Incomplete,
                "Search/paging converted unknown holdings into known zero.");
            browser.Search("missing-name"); await browser.PendingOperation;
            check(browser.State is { Matched: 0, Page: 0, Error: null } && browser.State.Items.IsEmpty, "Empty local search retained old rows.");
            browser.Search(""); await browser.PendingOperation;
            browser.Move(1); await browser.PendingOperation;
            var shownBefore = browser.State;
            browser.SetSource("offline-a", [Holding(1, "Changed saved label", 0)], true);
            var updating = browser.State;
            check(updating.Items == shownBefore.Items && updating.Total == shownBefore.Total && updating.Matched == shownBefore.Matched ||
                !updating.Busy && updating.Items.Single().Name == "Changed saved label", "A saved update of the same ledger emptied the shown page.");
            await browser.PendingOperation;
            check(browser.State.Page == 0 && browser.State.Items.Single().Name == "Changed saved label", "Live source shrink retained an invalid page/name.");
            browser.SetSource("real-a", source, false);
            check(browser.State is { Busy: true, Items.IsEmpty: true } or { Busy: false, Total: 608 }, "Another ledger showed rows of the previous one.");
            await browser.PendingOperation;
            browser.Search("LiveName 601"); await browser.PendingOperation;
            check(browser.State.Items.Single().Holding.Asset.Id == 601 && calls > 0, "Resolved display-name search only searched raw Item IDs.");
            browser.SetSource("offline-b", [Holding(1, "Synthetic should stay", 0)], true); await browser.PendingOperation;
            check(browser.State.Search == "" && browser.State.Items.Single().Name == "Synthetic should stay", "Source switch retained real-name/search state.");
            var invalid = false;
            try { browser.Search(new string('x', 257)); } catch (ArgumentException) { invalid = true; }
            check(invalid && !browser.State.Busy, "Invalid search corrupted the active state.");
        }
        finally { await browser.StopAsync(); }
        await CancellationAsync(check);
        await LargeAsync(root, check);
        Console.WriteLine("Saved asset name/ID search, all pages, unknown/zero and cancellation/source isolation passed.");
    }

    private static async Task CancellationAsync(Action<bool, string> check)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        await using var names = new AssetNameCache(async (asset, token) =>
        { Interlocked.Increment(ref count); if (asset.Id == 900) { entered.TrySetResult(); await release.Task.WaitAsync(token); } return "Resolved " + asset.Id; }, capacity: 2, pendingCapacity: 1);
        var browser = new SavedAssetBrowser(names);
        try
        {
            names.Display(new(AssetNamespace.Item, 900), "saved"); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var stop = new CancellationTokenSource();
            var cancelled = names.ResolveAsync(new(AssetNamespace.Item, 900), "other", token: stop.Token).AsTask();
            var queued = names.ResolveAsync(new(AssetNamespace.Item, 901), "queue full").AsTask();
            check(names.PendingCount == 1 && !queued.IsCompleted, "Async name resolution escaped queue bounds or blocked the caller.");
            stop.Cancel(); var observed = false;
            try { await cancelled; } catch (OperationCanceledException) { observed = true; }
            check(observed && names.PendingCount == 1 && count == 1, "Cancelling one name waiter cancelled/duplicated shared display lookup.");
            browser.SetSource("old-character", [Holding(900, "old", 99)], false);
            var stale = browser.PendingOperation;
            browser.SetSource("new-character", [Holding(1, "new", 0)], true);
            await browser.PendingOperation.WaitAsync(TimeSpan.FromSeconds(5)); await stale;
            check(browser.State.Error is null && browser.State.Items.Single() is { Name: "new", Holding.KnownQuantity: 0 },
                "Blocked old static-name lookup leaked into another character/source or blocked its load.");
            release.TrySetResult();
            check(await queued.WaitAsync(TimeSpan.FromSeconds(5)) == "Resolved 901" && count == 2, "Queue-full async name waiter did not recover.");
        }
        finally { release.TrySetResult(); await browser.StopAsync(); }
        var stopped = new AssetNameCache((_, _) => ValueTask.FromResult<string?>("unused"));
        await stopped.DisposeAsync();
        check(await stopped.ResolveAsync(new(AssetNamespace.Item, 1), "after stop") == "after stop", "Disposed name cache left an async waiter unowned.");
    }

    private static async Task LargeAsync(string root, Action<bool, string> check)
    {
        var count = 0;
        await using var names = new AssetNameCache((asset, _) => { Interlocked.Increment(ref count); return ValueTask.FromResult<string?>("Display asset " + asset.Id); });
        var browser = new SavedAssetBrowser(names);
        try
        {
            var input = Enumerable.Range(1, SavedAssetBrowser.MaximumAssets).Select(i => Holding((uint)i)).ToImmutableArray();
            var memory = GC.GetTotalMemory(true); var timer = Stopwatch.StartNew();
            browser.SetSource("large-offline-check-real-name-path", input, false); await browser.PendingOperation;
            var prepareMs = timer.Elapsed.TotalMilliseconds;
            check(browser.State.Error is null && browser.State.Total == 16384 && count == 16384 && names.CachedCount <= 4096,
                "Large saved view escaped asset/name-cache limits.");
            timer.Restart(); browser.Search("Display asset 1"); await browser.PendingOperation;
            var searchMs = timer.Elapsed.TotalMilliseconds;
            check(browser.State.Matched > 200 && browser.State.Items[0].Holding.Asset.Id == 1 && count == 16384,
                "Name cache eviction lost prepared early names or re-queried the sheet during search.");
            timer.Restart(); browser.Move(1); await browser.PendingOperation;
            var pageMs = timer.Elapsed.TotalMilliseconds;
            check(browser.State.Page == 1 && browser.State.Items.Length == 200 && count == 16384, "Local page movement repeated static-data reads.");
            await File.WriteAllTextAsync(Path.Combine(root, "asset-browser-benchmark.json"), JsonSerializer.Serialize(new {
                Assets = input.Length, PrepareMs = prepareMs, SearchMs = searchMs, NextPageMs = pageMs,
                ManagedMemoryDeltaBytes = GC.GetTotalMemory(true) - memory, WorkingSetBytes = Process.GetCurrentProcess().WorkingSet64,
                Scope = "Synthetic saved DTOs and synthetic name callback; not game sheet timing or game performance"
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { await browser.StopAsync(); }
    }
}
