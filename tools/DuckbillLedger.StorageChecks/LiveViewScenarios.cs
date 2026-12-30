using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class LiveViewScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var key = new CharacterKey(GameRegion.Korea, 0xf700000000000001);
        var item = new AssetKey(AssetNamespace.Item, 12042);
        var other = new AssetKey(AssetNamespace.Item, 4220);
        LedgerDomain Domain(int n) => new("character", key.ContentId, n);
        var path = Path.Combine(root, "live-view", "ledger.db");
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var filter = new HistoryFilter(new(DateTimeOffset.UnixEpoch, clock.GetUtcNow().AddDays(1)));
        CaptureEnvelope Q(LedgerSession s, long seq, params DomainUpdate[] updates) =>
            new(key, new(s.Id, "offline-live-view", seq), clock.GetUtcNow(), seq, "current-view", "offline live-view test", [.. updates], []);
        CharacterRecordingStatus Live(LedgerWorkspace writer) => new(RecordingPhase.Ready, writer.Session, path, writer.Status, null, null);

        var oldSession = new LedgerSession(Guid.NewGuid(), key);
        await using (var oldWriter = await LedgerWorkspace.OpenAsync(path, oldSession, LedgerPurpose.Character))
        {
            oldWriter.TryEnqueue(Q(oldSession, 1,
                new(Domain(0), 1, true, true, [new(item, "item", false, null, 690)]),
                new(Domain(1), 1, true, true, [new(other, "other", false, null, 460)])));
            await oldWriter.FlushAsync();
        }
        var browser = new LedgerBrowser(timeProvider: clock);
        browser.Refresh(filter); await browser.PendingOperation;
        browser.Open(path, key, LedgerPurpose.Character); await browser.PendingOperation;
        var oldFence = browser.State.Dashboard!.Fence;
        var session = new LedgerSession(Guid.NewGuid(), key);
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        var live = Live(writer);
        check(browser.RefreshLiveView(live), "A new session with unchanged commit fence did not refresh coverage.");
        await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Dashboard!.Fence == oldFence &&
            browser.State.AssetTotals.All(t => t.KnownQuantity is null && t.Incomplete),
            "New session coverage invalidation with no new observation was hidden.");
        writer.TryEnqueue(Q(session, 1,
            new(Domain(0), 1, true, true, [new(item, "item", false, null, 689)]),
            new(Domain(1), 1, true, true, [new(other, "other", false, null, 460)])));
        await writer.FlushAsync(); live = Live(writer);
        check(browser.State.AssetTotals.All(t => t.KnownQuantity is null),
            "Stale-view reproduction unexpectedly changed without a new query.");
        clock.Advance(TimeSpan.FromSeconds(2));
        check(browser.RefreshLiveView(live), "Committed rebaseline did not schedule an unfiltered live refresh.");
        await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Filter == filter &&
            browser.State.AssetTotals.Single(t => t.Asset == item).KnownQuantity == 689 &&
            browser.State.AssetTotals.Single(t => t.Asset == other).KnownQuantity == 460 && browser.State.AssetTotals.All(t => !t.Incomplete),
            "Unfiltered holdings remained incomplete until related-history navigation.");
        var pending = browser.PendingOperation;
        check(!browser.RefreshLiveView(live) && ReferenceEquals(pending, browser.PendingOperation),
            "Unchanged saved status caused another database read.");
        check(!browser.RefreshLiveView(live with { Path = Path.Combine(root, "different", "ledger.db") }) &&
            !browser.RefreshLiveView(live with { Session = new(Guid.NewGuid(), new(GameRegion.Korea, key.ContentId + 1)) }),
            "Another path or character triggered a live refresh.");

        writer.TryEnqueue(Q(session, 2, new DomainUpdate(Domain(0), 1, false, true, [new(item, "item", false, 689, 688)])));
        await writer.FlushAsync(); live = Live(writer);
        clock.Advance(TimeSpan.FromSeconds(1));
        check(!browser.RefreshLiveView(live) && ReferenceEquals(pending, browser.PendingOperation), "Live refresh ignored the two-second rate limit.");
        clock.Advance(TimeSpan.FromSeconds(1));
        check(browser.RefreshLiveView(live), "Saved change did not refresh after the rate limit elapsed.");
        await browser.PendingOperation;
        check(browser.State.AssetTotals.Single(t => t.Asset == item).KnownQuantity == 688,
            "Live refresh did not expose the latest committed quantity.");

        writer.ReportGap(session, [Domain(1)], "offline missing location"); await writer.FlushAsync();
        clock.Advance(TimeSpan.FromSeconds(2)); browser.RefreshLiveView(Live(writer)); await browser.PendingOperation;
        check(browser.State.AssetTotals.All(t => t.Incomplete) && browser.State.AssetTotals.Single(t => t.Asset == other).KnownQuantity is null &&
            browser.State.AssetTotals.Single(t => t.Asset == other).Locations.Single().Quantity == 460,
            "Live refresh hid an actual gap or discarded the last observed value.");
        browser.Refresh(filter with { ItemId = item.Id }); await browser.PendingOperation;
        check(browser.State.AssetTotals.Single().Incomplete && browser.State.AssetTotals.Single().KnownQuantity == 688,
            "An item filter incorrectly cured another observed location's gap.");
        writer.TryEnqueue(Q(session, 3, new DomainUpdate(Domain(1), 2, true, true, [new(other, "other", false, null, 461)])));
        await writer.FlushAsync(); clock.Advance(TimeSpan.FromSeconds(2));
        browser.RefreshLiveView(Live(writer)); await browser.PendingOperation;
        check(browser.State.Filter.ItemId == item.Id && !browser.State.AssetTotals.Single().Incomplete,
            "Live baseline recovery changed the filter or left stale coverage.");
        browser.ResetFilters(); await browser.PendingOperation;
        check(browser.State.AssetTotals.Length == 2 && browser.State.AssetTotals.Single(t => t.Asset == other).KnownQuantity == 461 &&
            browser.State.AssetTotals.All(t => !t.Incomplete), "Whole-list coverage differed from related-item coverage after the same recovery.");

        var offline = new LedgerBrowser(timeProvider: clock);
        offline.CreateOffline(Path.Combine(root, "live-view-offline")); await offline.PendingOperation;
        check(!offline.RefreshLiveView(Live(writer) with { Path = offline.State.Path, Session = new(Guid.NewGuid(), offline.State.Character) }),
            "Live writer status refreshed an offline sample.");
        await offline.StopAsync();

        browser.Export(Path.Combine(root, "live-view", "export.csv")); await browser.PendingOperation;
        check(browser.State.Error is null && browser.State.Result is not null, "Live-view export setup failed.");
        var source = browser.State;
        check(browser.TryOpenRelatedHistory(source, source.Filter.ForAsset(item, false), HistoryOrigin.Assets),
            "Visible holding was rejected.");
        await browser.PendingOperation;
        writer.TryEnqueue(Q(session, 4, new DomainUpdate(Domain(0), 1, false, true, [new(item, "item", false, 688, 687)])));
        await writer.DisposeAsync();
        var closed = new CharacterRecordingStatus(RecordingPhase.Stopped, default, null, null, new(session, path, writer.Status), null);
        clock.Advance(TimeSpan.FromSeconds(2));
        var frozen = browser.State;
        check(frozen is { HistoryReturn.Origin: HistoryOrigin.Assets, Error: null } && !browser.RefreshLiveView(closed) &&
            ReferenceEquals(frozen, browser.State), "Live refresh discarded the asset drill-down.");
        check(browser.TryReturnFromHistory(frozen), "Return from frozen asset denied.");
        await browser.PendingOperation;
        check(ReferenceEquals(source.Dashboard, browser.State.Dashboard) && browser.State.AssetTotals.Single(t => t.Asset == item).KnownQuantity == 688,
            "Return showed the late holding instead of the clicked snapshot.");
        check(browser.RefreshLiveView(closed), "Normal recording stop did not refresh its drained final records.");
        await browser.PendingOperation;
        check(browser.State.Dashboard!.CleanShutdown && browser.State.AssetTotals.Single(t => t.Asset == item).KnownQuantity == 687,
            "Final saved holdings or clean shutdown were missing after stop.");
        await browser.StopAsync();
        clock.Advance(TimeSpan.FromSeconds(2));
        check(!browser.RefreshLiveView(closed), "A stopped browser restarted a live query.");
        Console.WriteLine("Saved-status live holdings refresh, throttling and gap recovery checks passed.");
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => current.UtcTicks;
        public void Advance(TimeSpan duration) => current += duration;
    }
}
