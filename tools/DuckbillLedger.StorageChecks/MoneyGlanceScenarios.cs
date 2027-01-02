using DuckbillLedger.Core;
using DuckbillLedger.Core.Capture;
using DuckbillLedger.Core.Ledger;
using DuckbillLedger.Infrastructure.Storage;

/// <summary>The amount for the server info bar and the period since the login, on an invented ledger.</summary>
internal static class MoneyGlanceScenarios
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var character = new CharacterKey(GameRegion.Korea, 9966); var session = new LedgerSession(Guid.NewGuid(), character); var path = Path.Combine(root, "money-glance", "ledger.db");
        var wallet = new LedgerDomain("character", character.ContentId, 2000); var gil = new AssetKey(AssetNamespace.Item, 1); var clock = new Clock(new(2027, 1, 1, 22, 0, 0, TimeSpan.Zero)); long number = 0, had = 10_000;
        await using var writer = await LedgerWorkspace.OpenAsync(path, session, LedgerPurpose.Character);
        async Task Change(long amount, bool known)
        {
            long? before = amount == 0 ? null : had; had += amount; var size = Math.Abs(amount);
            FlowLeg[] flows = amount == 0 ? [] : known ? [new(wallet, gil, "Gil", true, amount > 0 ? FlowKind.Acquisition : FlowKind.Expenditure, size, Confidence.Estimated, true, "synthetic", IsOutflow: amount < 0, Cause: amount > 0 ? FlowCause.GilObtained : FlowCause.Teleport)] :
                [new(wallet, gil, "Gil", true, FlowKind.Unknown, size, Confidence.Unclassified, true, "synthetic", IsOutflow: amount < 0)];
            if (writer.TryEnqueue(new(character, new(session.Id, CharacterInventoryProjector.Source, ++number), clock.GetUtcNow().AddMilliseconds(-1), clock.GetTimestamp(), "offline-glance/v1", "synthetic gil",
                [new(wallet, 1, before is null, true, [new(gil, "Gil", true, before, had)])], [.. flows])) != AdmissionResult.Accepted) throw new InvalidOperationException("Sample gil was not accepted.");
            await writer.FlushAsync();
        }
        CharacterRecordingStatus Live() => new(RecordingPhase.Ready, session, path, writer.Status, null, null);
        var errors = 0; var glance = new MoneyGlance(_ => errors++, clock);
        check(!glance.Follow(new(RecordingPhase.Opening, session, path, null, null, null), MoneyPeriodPreset.Today, null) && glance.Value is null, "An opening ledger was read.");
        await Change(0, true); await Change(1_000, true);
        check(glance.Follow(Live(), MoneyPeriodPreset.Today, null), "The first amount was not read."); await glance.Pending;
        check(glance.Value is { Income: 1_000, Expense: 0, Net: 1_000, UnknownIn: 0, Period: MoneyPeriodPreset.Today } value && value.Character == character && value.Range.FromUtc == new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), "The first amount is wrong.");
        var idle = glance.Pending; clock.Advance(TimeSpan.FromMinutes(1)); for (var i = 0; i < 100; i++) glance.Follow(Live(), MoneyPeriodPreset.Today, null);
        check(ReferenceEquals(idle, glance.Pending), "The ledger was read again without a new record.");
        await Change(-300, true); await Change(45, false); await Change(-5, false); var busy = glance.Follow(Live(), MoneyPeriodPreset.Today, null); await glance.Pending;
        check(busy && glance.Value is { Income: 1_000, Expense: 300, Net: 700, UnknownIn: 45, UnknownOut: 5 }, "New records did not change the amount, or an unknown change is in it.");
        await Change(7, true); check(!glance.Follow(Live(), MoneyPeriodPreset.Today, null) && glance.Value!.Net == 700, "Two reads followed each other at once.");
        clock.Advance(TimeSpan.FromSeconds(2)); glance.Follow(Live(), MoneyPeriodPreset.Today, null); await glance.Pending; check(glance.Value!.Net == 707, "The last record was left out.");
        // The session goes on after midnight. The day does not.
        var login = new DateTimeOffset(2027, 1, 1, 22, 0, 30, TimeSpan.Zero); clock.Advance(TimeSpan.FromHours(3)); await Change(11, true); glance.Follow(Live(), MoneyPeriodPreset.Today, login); await glance.Pending;
        check(glance.Value is { Net: 11 } day && day.Range.FromUtc == new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero), "The next day shows the amount of the last one.");
        check(glance.Follow(Live(), MoneyPeriodPreset.ThisSession, login) && (glance.Value is null || glance.Value.Period == MoneyPeriodPreset.ThisSession), "Another period waited, or showed the old amount."); await glance.Pending;
        check(glance.Value is { Period: MoneyPeriodPreset.ThisSession, Income: 18, Expense: 300 } own && own.Range.FromUtc == login, "The session is cut at midnight.");

        // The window: the same period, and a later login.
        DateTimeOffset? known = null; var browser = new LedgerBrowser(timeProvider: clock, sessionStart: who => who == character ? known : null); browser.SetStartPeriod(MoneyPeriodPreset.ThisSession);
        browser.Open(path, character, LedgerPurpose.Character); await browser.PendingOperation;
        check(browser.State is { Error: null, MoneyPeriod: MoneyPeriodPreset.Today } today && today.MoneyFlow!.Income(true) == 11 && browser.SessionStart(today) is null, "Without a login the day was not shown by its name.");
        known = login; browser.SelectMoneyPeriod(MoneyPeriodPreset.ThisSession); await browser.PendingOperation;
        check(browser.State is { MoneyPeriod: MoneyPeriodPreset.ThisSession } now && now.MoneyFlow!.Income(true) == 18 && now.MoneyFlow.Expense(true) == 300 && now.Filter.Range == new HistoryRange(login, clock.GetUtcNow()), "The window and the bar differ.");
        browser.LoadMoneyTrend(StatisticsPeriod.Day); await browser.PendingOperation; check(browser.State.MoneyTrend is { } chart && chart.Points.Sum(p => p.Amounts.Income(true)) == 18, "The chart of a session over midnight lost an amount.");
        clock.Advance(TimeSpan.FromSeconds(5)); known = clock.GetUtcNow().AddSeconds(-1); clock.Advance(TimeSpan.FromSeconds(5)); check(browser.RefreshMoneyDashboard(Live()), "A new login was not noticed."); await browser.PendingOperation;
        check(browser.State.Filter.Range.FromUtc == known && browser.State.MoneyFlow!.Income(true) == 0, "A new login kept the old session."); await browser.StopAsync();

        // A file that cannot be read is said once, and its amount disappears.
        var broken = Live() with { Path = Path.Combine(root, "money-glance", "missing.db") }; glance.Follow(broken, MoneyPeriodPreset.Today, null); await glance.Pending;
        check(glance.Value is null && errors == 1, "A failed read kept an amount or was silent."); clock.Advance(TimeSpan.FromMinutes(5)); glance.Follow(broken, MoneyPeriodPreset.Today, null); await glance.Pending; check(errors == 1, "One failure was reported again.");
        glance.Follow(Live(), MoneyPeriodPreset.Today, null); await glance.Pending; check(glance.Value is { Net: 11 }, "The amount did not come back.");
        check(!glance.Follow(Live() with { Phase = RecordingPhase.Stopped }, MoneyPeriodPreset.Today, null) && glance.Value is null, "A stopped recording kept its amount.");
        await glance.StopAsync(); check(!glance.Follow(Live(), MoneyPeriodPreset.Today, null), "A stopped reader began again.");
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
