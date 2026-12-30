using System.Text.Json;
using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

internal static class MoneyLiveScenarios
{
    // Artifact-only synthetic DB, Character purpose solely to exercise the live source guard.
    // No game, recorder service or real character database is used.
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9955);
        var session = new LedgerSession(Guid.NewGuid(), character);
        var wallet = new LedgerDomain("character", character.ContentId, 2000);
        var gil = new AssetKey(AssetNamespace.Item, 1);
        var clock = new Clock(new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var path = Path.Combine(root, "money-live", "ledger.db");
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        long seq = 0, balance = 10_000;
        CaptureEnvelope Q(LedgerSession owner, long? before, long after) => new(character,
            new(owner.Id, CharacterInventoryProjector.Source, ++seq), clock.GetUtcNow().AddMilliseconds(-1), clock.GetTimestamp(),
            "offline-money-live/v1", "synthetic live money", [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, after)])],
            before is { } b && b != after ? [new(wallet, gil, "Gil", true, FlowKind.Unknown, Math.Abs(after - b), Confidence.Unclassified,
                true, "synthetic unknown", IsOutflow: after < b)] : []);
        void Enqueue(CaptureEnvelope value)
        { if (writer.TryEnqueue(value) != AdmissionResult.Accepted) throw new InvalidOperationException("Live money fixture admission failed."); }
        CharacterRecordingStatus Live(LedgerWorkspace w) => new(RecordingPhase.Ready, w.Session, path, w.Status, null, null);
        Enqueue(Q(session, null, balance)); await writer.FlushAsync();
        var browser = new LedgerBrowser(defaultMonths: 6, timeProvider: clock);
        browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        var initial = browser.State;
        var status = browser.MoneyDashboardStatus(Live(writer));
        check(status.Mode == MoneyDashboardMode.Following && status.PendingSavedChanges && initial.MoneyFlow!.LastBalance == balance,
            "Current money dashboard did not follow matching managed recorder metadata.");
        var idle = browser.PendingOperation;
        for (var i = 0; i < 100; i++) browser.MoneyDashboardStatus(Live(writer));
        check(ReferenceEquals(idle, browser.PendingOperation), "Reading live dashboard status started SQL/background work.");
        check(browser.RefreshMoneyDashboard(Live(writer)), "Initial live session metadata was not adopted."); await browser.PendingOperation;
        check(!browser.RefreshMoneyDashboard(Live(writer)) && !browser.MoneyDashboardStatus(Live(writer)).PendingSavedChanges,
            "Unchanged saved status repeatedly refreshed dashboard.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var initialChart = browser.State.MoneyTrend!;
        clock.Advance(TimeSpan.FromSeconds(3));
        var bonus = Q(session, balance, balance + 12000); balance += 12000; Enqueue(bonus); await writer.FlushAsync();
        var pausedOperation = browser.PendingOperation;
        status = browser.MoneyDashboardStatus(Live(writer), enabled: false);
        check(status.Mode == MoneyDashboardMode.Paused && status.PendingSavedChanges && !browser.RefreshMoneyDashboard(Live(writer), enabled: false) &&
            ReferenceEquals(pausedOperation, browser.PendingOperation) && browser.State.MoneyFlow!.LastBalance == 10000,
            "Paused dashboard scheduled SQL or changed the inspected amounts.");
        check(browser.MoneyDashboardStatus(Live(writer), inspecting: true).Mode == MoneyDashboardMode.Inspecting &&
            !browser.RefreshMoneyDashboard(Live(writer), inspecting: true), "Open detail/input inspection did not hold automatic refresh.");
        check(browser.RefreshMoneyDashboard(Live(writer)), "Resuming current dashboard did not schedule saved update."); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.LastBalance == balance && browser.State.MoneyFlow.UnresolvedIn == 12000 && browser.State.MoneyFlow.Income(true) == 0 &&
            browser.State.Filter.Range.ToUtc == clock.GetUtcNow(),
            "Committed raw money change failed to update range/balance/unresolved totals.");
        check(browser.State.MoneyTrend is { } together && !ReferenceEquals(together, initialChart) && together.Matches(browser.State.MoneyFlow) &&
            together.Fence == browser.State.Dashboard!.Fence && together.Range == browser.State.Filter.Range && together.Period == StatisticsPeriod.Day &&
            together.Points.Sum(p => p.UnresolvedIn) == 12000,
            "Automatic update did not publish the new totals with a chart of the same saved view.");
        check(initialChart.Fence < browser.State.Dashboard!.Fence, "Automatic dashboard did not advance its saved fence.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        var rawChart = browser.State.MoneyTrend!;
        check(rawChart.Points.Sum(p => p.UnresolvedIn) == 12000, "Automatic dashboard chart lost unresolved raw money.");
        var log = new CauseLog(new(session.Id, CauseLogContracts.LogSource, ++seq), Guid.NewGuid(), 2246,
            CauseActor.Local, gil, 12000, 0, bonus.ObservedAt, bonus.MonotonicTicks);
        var matcher = new CharacterCauseMatcher(TimeSpan.TicksPerSecond); matcher.Begin(session); matcher.AddQuantity(bonus); matcher.AddLog(log);
        var receipt = matcher.Advance(bonus.MonotonicTicks + 2 * TimeSpan.TicksPerSecond).Single() with
            { Id = new(session.Id, CauseLogContracts.FlowSource, ++seq) };
        Enqueue(new(character, log.Id, log.ObservedAt, log.MonotonicTicks, "cause-log/v1", JsonSerializer.Serialize(log), [], []));
        Enqueue(receipt); await writer.FlushAsync();
        clock.Advance(TimeSpan.FromSeconds(1));
        var beforeThrottle = browser.PendingOperation;
        check(browser.MoneyDashboardStatus(Live(writer)).PendingSavedChanges && !browser.RefreshMoneyDashboard(Live(writer)) &&
            ReferenceEquals(beforeThrottle, browser.PendingOperation), "Cause-only update bypassed two-second throttle.");
        clock.Advance(TimeSpan.FromSeconds(1));
        check(browser.RefreshMoneyDashboard(Live(writer)), "Saved late cause did not refresh after throttle."); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.Income(true) == 12000 && browser.State.MoneyFlow.UnresolvedIn == 0 && browser.State.MoneyFlow.LastBalance == balance,
            "Late interpretation did not update source totals/unresolved amounts without another quantity event.");
        check(browser.State.MoneyTrend is { } settled && settled.Matches(browser.State.MoneyFlow!) && settled.Points.Sum(p => p.Amounts.Income(true)) == 12000 &&
            settled.Points.Sum(p => p.UnresolvedIn) == 0, "Late interpretation left the previous chart beside the new totals.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation;
        check(browser.State.MoneyTrend!.Points.Sum(p => p.Amounts.Income(true)) == 12000 && browser.State.MoneyTrend.Points.Sum(p => p.UnresolvedIn) == 0,
            "Reprepared graph duplicated a late classification or kept stale raw unknown.");
        var oldGraph = browser.State.MoneyTrend;
        browser.NextMoneyTrend(); await browser.PendingOperation;
        clock.Advance(TimeSpan.FromSeconds(3)); Enqueue(Q(session, balance, balance + 10)); balance += 10; await writer.FlushAsync();
        check(browser.State.MoneyTrend!.WindowToUtc < browser.State.MoneyTrend.Range.ToUtc &&
            browser.MoneyDashboardStatus(Live(writer)).Mode == MoneyDashboardMode.Inspecting && !browser.RefreshMoneyDashboard(Live(writer)),
            "Older chart window jumped to new money records while being inspected.");
        browser.NextMoneyTrend(first: true); await browser.PendingOperation;
        check(browser.State.MoneyTrend!.WindowFromUtc == oldGraph!.WindowFromUtc && browser.RefreshMoneyDashboard(Live(writer)),
            "Latest chart view did not resume current saved updates."); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.LastBalance == balance, "Resumed graph/current view kept old balance.");
        browser.LoadMoneyTrend(StatisticsPeriod.Week); await browser.PendingOperation;
        clock.Advance(TimeSpan.FromSeconds(3)); Enqueue(Q(session, balance, balance + 7)); balance += 7; await writer.FlushAsync();
        check(browser.RefreshMoneyDashboard(Live(writer)), "Weekly chart stopped automatic updates.");
        var updating = browser.PendingOperation; var torn = false;
        while (!updating.IsCompleted)
        {
            var seen = browser.State;
            torn |= !seen.Busy && seen.MoneyTrend?.Matches(seen.MoneyFlow!) != true;
        }
        await updating;
        check(!torn && browser.State.MoneyFlow!.LastBalance == balance && browser.State.MoneyTrend is { Period: StatisticsPeriod.Week } weekly &&
            weekly.Matches(browser.State.MoneyFlow), "Automatic update showed totals without their chart or changed the chart period.");
        clock.Advance(TimeSpan.FromSeconds(3)); Enqueue(Q(session, balance, balance + 7)); balance += 7; await writer.FlushAsync();
        check(browser.RefreshLiveView(Live(writer)), "Other pages stopped following saved changes."); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.LastBalance == balance && browser.State.MoneyTrend is null,
            "Another page's update kept an old chart or read a chart it does not show.");
        var money = browser.State.MoneyFlow;
        clock.Advance(TimeSpan.FromSeconds(3)); Enqueue(Q(session, balance, balance - 500)); balance -= 500; await writer.FlushAsync();
        browser.OpenMoneyHistory(money!, FlowCause.RouletteBonus);
        var manual = browser.PendingOperation;
        check(!browser.RefreshMoneyDashboard(Live(writer)) && ReferenceEquals(manual, browser.PendingOperation),
            "Automatic following interrupted/replaced explicit source navigation."); await manual;
        status = browser.MoneyDashboardStatus(Live(writer));
        check(status.Mode == MoneyDashboardMode.Snapshot && status.PendingSavedChanges && !browser.RefreshMoneyDashboard(Live(writer)) &&
            browser.State.Filter.Cause == FlowCause.RouletteBonus && browser.State.Dashboard!.Fence == money!.Fence,
            "Pinned source history lost its captured source/range/fence.");
        browser.FollowMoneyDashboard(); await browser.PendingOperation;
        var current = browser.State;
        check(current.Error is null && current.UsesDefaultPeriod && current.Filter.ItemId is null && current.Filter.Domain is null &&
            current.Filter.Cause is null && !current.Filter.UnresolvedMoneyOnly && current.Detail is null && current.ActivityDetail is null &&
            current.Filter.Range == HistoryRange.RecentMonths(clock.GetLocalNow(), 6) && current.MoneyFlow!.LastBalance == balance,
            "Current-flow button failed to reset explicit conditions/details or load default recent saved data.");
        browser.OpenUnresolvedMoneyHistory(current.MoneyFlow!); await browser.PendingOperation;
        check(browser.State.Filter.UnresolvedMoneyOnly && browser.MoneyDashboardStatus(Live(writer)).Mode == MoneyDashboardMode.Snapshot &&
            !browser.RefreshMoneyDashboard(Live(writer)), "Unresolved-only inspection was auto-refreshed.");
        browser.FollowMoneyDashboard(); await browser.PendingOperation;
        var absoluteRange = new HistoryRange(clock.GetUtcNow().AddDays(-1), clock.GetUtcNow());
        browser.Refresh(new(absoluteRange), false); await browser.PendingOperation;
        check(browser.MoneyDashboardStatus(Live(writer)).Mode == MoneyDashboardMode.Snapshot && !browser.RefreshMoneyDashboard(Live(writer)),
            "Unfiltered custom date range moved automatically.");
        browser.FollowMoneyDashboard(); await browser.PendingOperation;
        foreach (var narrowed in new[] { new HistoryFilter(absoluteRange, Confidence: Confidence.Estimated),
            new HistoryFilter(absoluteRange, GapsOnly: true), new HistoryFilter(absoluteRange, ItemId: 1),
            new HistoryFilter(absoluteRange, Domain: wallet.ToString()), new HistoryFilter(absoluteRange, Cause: FlowCause.RouletteBonus) })
        {
            browser.Refresh(narrowed, true); await browser.PendingOperation;
            check(browser.MoneyDashboardStatus(Live(writer)).Mode == MoneyDashboardMode.Snapshot && !browser.RefreshMoneyDashboard(Live(writer)),
                "A narrowed recent-period dashboard was followed automatically.");
        }
        browser.FollowMoneyDashboard(); await browser.PendingOperation;
        var unchanged = browser.PendingOperation;
        var live = Live(writer);
        foreach (var foreign in new[] { live with { Path = Path.Combine(root, "not-this-wallet.db") },
            live with { Session = new(Guid.NewGuid(), new(GameRegion.Korea, character.ContentId + 1)) },
            live with { Phase = RecordingPhase.Opening }, live with { Phase = RecordingPhase.Faulted }, live with { Path = null }, live with { Storage = null } })
            check(browser.MoneyDashboardStatus(foreign).Mode == MoneyDashboardMode.Unavailable && !browser.RefreshMoneyDashboard(foreign) &&
                ReferenceEquals(unchanged, browser.PendingOperation), "Wrong/unready recorder status triggered dashboard SQL/source switch.");
        var offline = new LedgerBrowser(timeProvider: clock);
        offline.CreateOffline(Path.Combine(root, "money-live-offline")); await offline.PendingOperation;
        var offlineStatus = live with { Path = offline.State.Path, Session = new(Guid.NewGuid(), offline.State.Character) };
        check(offline.MoneyDashboardStatus(offlineStatus).Mode == MoneyDashboardMode.Unavailable && !offline.RefreshMoneyDashboard(offlineStatus),
            "Live status updated an offline sample."); await offline.StopAsync();
        browser.Open(Path.Combine(root, "missing-money", "ledger.db"), character, LedgerPurpose.Character); await browser.PendingOperation;
        var failed = browser.PendingOperation;
        check(browser.State.Error is not null && browser.MoneyDashboardStatus(live).Mode == MoneyDashboardMode.Error &&
            !browser.RefreshMoneyDashboard(live) && ReferenceEquals(failed, browser.PendingOperation), "Read error caused automatic retry loop.");
        browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State.Error is null && browser.MoneyDashboardStatus(live).Mode == MoneyDashboardMode.Following,
            "Explicit successful source open did not recover live dashboard availability.");
        clock.Advance(TimeSpan.FromSeconds(3)); Enqueue(Q(session, balance, balance + 25)); balance += 25; await writer.DisposeAsync();
        var closed = new CharacterRecordingStatus(RecordingPhase.Stopped, default, null, null, new(session, path, writer.Status), null);
        check(browser.MoneyDashboardStatus(closed).Mode == MoneyDashboardMode.Stopped && browser.RefreshMoneyDashboard(closed),
            "Final drained stop did not load saved dashboard changes."); await browser.PendingOperation;
        check(browser.State.MoneyFlow!.LastBalance == balance && browser.State.Dashboard!.CleanShutdown &&
            !browser.MoneyDashboardStatus(closed).PendingSavedChanges && !browser.RefreshMoneyDashboard(closed),
            "Stopped dashboard missed final money/clean state or repeated identical reads.");
        check(browser.State.MoneyTrend is null, "Automatic update read a chart that was never opened.");
        var nextSession = new LedgerSession(Guid.NewGuid(), character);
        await using (var nextWriter = await LedgerWorkspace.OpenAsync(path, nextSession, LedgerPurpose.Character))
        {
            clock.Advance(TimeSpan.FromSeconds(3));
            check(browser.MoneyDashboardStatus(Live(nextWriter)).PendingSavedChanges && browser.RefreshMoneyDashboard(Live(nextWriter)),
                "New recording session with unchanged fence did not refresh coverage."); await browser.PendingOperation;
            check(browser.State.MoneyFlow!.BalanceCoverage != DomainCoverage.LastKnown,
                "New-session dashboard kept old wallet labeled current known.");
            var baseline = Q(nextSession, null, 21000);
            if (nextWriter.TryEnqueue(baseline) != AdmissionResult.Accepted) throw new InvalidOperationException("New live session fixture failed.");
            await nextWriter.FlushAsync(); clock.Advance(TimeSpan.FromSeconds(2));
            check(browser.RefreshMoneyDashboard(Live(nextWriter)), "New-session baseline did not refresh dashboard."); await browser.PendingOperation;
            check(browser.State.MoneyFlow!.LastBalance == 21000 && browser.State.MoneyFlow.BalanceCoverage == DomainCoverage.LastKnown &&
                browser.State.MoneyFlow.Income(true) == 12000, "Session recovery baseline became income or remained unknown.");
        }
        await browser.StopAsync();
        check(browser.MoneyDashboardStatus(closed).Mode == MoneyDashboardMode.Unavailable && !browser.RefreshMoneyDashboard(closed),
            "Stopped browser restarted automatic dashboard queries.");
        await File.WriteAllTextAsync(Path.Combine(root, "money-live", "summary.json"), JsonSerializer.Serialize(new
        { Synthetic = true, Final = browser.State.MoneyFlow, LiveSession = browser.State.LiveSession,
            Scope = "Artifact-only managed saved-status/SQL/controller checks;no game/real DB/visual or long-run performance verification." }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => current;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => current.UtcTicks;
        public void Advance(TimeSpan duration) => current += duration;
    }
}
