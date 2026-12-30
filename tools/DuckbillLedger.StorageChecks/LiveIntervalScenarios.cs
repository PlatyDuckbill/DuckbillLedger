using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class LiveIntervalScenarios
{
    // Artifact-only synthetic ledger. The clock makes each timed read appear to take a chosen time.
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        static TimeSpan Seconds(double value) => TimeSpan.FromSeconds(value);
        check(LedgerBrowser.LiveRefreshInterval(TimeSpan.Zero) == Seconds(2) && LedgerBrowser.LiveRefreshInterval(Seconds(0.4)) == Seconds(2),
            "Fast ledgers no longer update every two seconds.");
        check(LedgerBrowser.LiveRefreshInterval(Seconds(1.8)) == Seconds(9), "A slow read did not lengthen the wait in proportion.");
        check(LedgerBrowser.LiveRefreshInterval(Seconds(60)) == Seconds(15) && LedgerBrowser.LiveRefreshInterval(TimeSpan.MaxValue) == Seconds(15),
            "A very slow read delayed automatic updates without a limit.");

        var character = new CharacterKey(GameRegion.Korea, 9956);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var clock = new Clock(new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var path = Path.Combine(root, "live-interval", "ledger.db");
        var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        try
        {
            long sequence = 0, balance = 1000;
            async Task SaveAsync()
            {
                var first = sequence == 0; var before = balance; if (!first) balance += 10;
                var saved = new CaptureEnvelope(character, new(session.Id, CharacterInventoryProjector.Source, ++sequence), clock.GetUtcNow().AddMilliseconds(-1),
                    clock.GetTimestamp(), "offline-live-interval/v1", "synthetic live interval",
                    [new(wallet, 1, first, true, [new(gil, "Gil", true, first ? null : before, balance)])],
                    first ? [] : [new(wallet, gil, "Gil", true, FlowKind.Unknown, 10, Confidence.Unclassified, true, "synthetic unknown")]);
                if (writer.TryEnqueue(saved) != AdmissionResult.Accepted) throw new InvalidOperationException("Live interval fixture admission failed.");
                await writer.FlushAsync();
            }
            CharacterRecordingStatus Live() => new(RecordingPhase.Ready, session, path, writer.Status, null, null);
            await SaveAsync();
            var browser = new LedgerBrowser(defaultMonths: 6, timeProvider: clock);
            browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
            check(browser.RefreshMoneyDashboard(Live()), "The new session was not followed."); await browser.PendingOperation;

            async Task<bool> UpdatesAfterAsync(double seconds, bool dashboard = true)
            {
                clock.Advance(Seconds(seconds));
                var started = dashboard ? browser.RefreshMoneyDashboard(Live()) : browser.RefreshLiveView(Live());
                await browser.PendingOperation; return started;
            }
            await SaveAsync();
            check(!await UpdatesAfterAsync(1.9) && await UpdatesAfterAsync(0.1), "A fast ledger did not update after two seconds.");
            check(browser.State.MoneyFlow!.LastBalance == balance, "The two-second update did not show the saved balance.");

            // The totals and their chart each take 0.6 seconds, 1.2 seconds in all.
            browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
            await SaveAsync(); clock.PerRead = Seconds(0.6);
            check(await UpdatesAfterAsync(3), "The first slow update did not start."); clock.PerRead = TimeSpan.Zero;
            check(browser.State.MoneyTrend is { } chart && chart.Matches(browser.State.MoneyFlow!), "The slow update lost its chart.");
            await SaveAsync();
            check(browser.MoneyDashboardStatus(Live()) is { Mode: MoneyDashboardMode.Following, PendingSavedChanges: true }, "Waiting saved changes were not reported.");
            // The update itself took 1.2 of the six seconds.
            check(!await UpdatesAfterAsync(4.7), "A slow ledger was read again before the longer wait ended.");
            check(!await UpdatesAfterAsync(0, dashboard: false), "Another page ignored the longer wait.");
            check(await UpdatesAfterAsync(0.1) && browser.State.MoneyFlow!.LastBalance == balance, "The saved change was not shown after the longer wait.");
            await SaveAsync();
            check(await UpdatesAfterAsync(2), "The wait did not shorten again after a fast read.");

            // A user's own request never waits, and its time sets the next automatic wait.
            await SaveAsync(); clock.PerRead = Seconds(2); browser.Refresh(); await browser.PendingOperation; clock.PerRead = TimeSpan.Zero;
            check(browser.State.MoneyFlow!.LastBalance == balance, "A manual refresh waited or missed the saved change.");
            await SaveAsync();
            check(!await UpdatesAfterAsync(5), "The time of a manual read was ignored.");

            // The last update after a normal stop only waits two seconds.
            var before = browser.State.Dashboard!.Fence;
            await writer.DisposeAsync();
            var closed = new CharacterRecordingStatus(RecordingPhase.Stopped, default, null, null, new(session, path, writer.Status), null);
            check(browser.RefreshMoneyDashboard(closed), "The final update waited behind a slow read."); await browser.PendingOperation;
            check(browser.State.Dashboard!.Fence > before && browser.State.Dashboard.CleanShutdown && browser.State.MoneyFlow!.LastBalance == balance &&
                browser.State.Error is null, "The final update did not show the last saved balance.");
            await browser.StopAsync();
        }
        finally { await writer.DisposeAsync(); }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset current = now;
        private bool reading;
        public TimeSpan PerRead { get; set; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() { lock (gate) return current; }
        // The timed reads ask for the time in pairs, at their start and end. Time passes at the end.
        public override long GetTimestamp()
        {
            lock (gate)
            {
                var stack = PerRead > TimeSpan.Zero ? Environment.StackTrace : "";
                if (stack.Contains("LoadAsync", StringComparison.Ordinal) || stack.Contains("WithMoneyTrendAsync", StringComparison.Ordinal))
                { if (reading) current += PerRead; reading = !reading; }
                return current.UtcTicks;
            }
        }
        public void Advance(TimeSpan duration) { lock (gate) current += duration; }
    }
}
