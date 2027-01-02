using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

internal static class LoginTimeChecks
{
    public static void Run(Action<bool, string> check)
    {
        var now = DateTimeOffset.Parse("2027-01-02T20:00:00+09:00"); var first = new CharacterKey(GameRegion.Korea, 991); var second = new CharacterKey(GameRegion.Korea, 992);
        var login = new LoginTime(); check(login.Since(first) is null && login.Kept is null, "An unseen character has a session.");
        login.LoggedIn(now); check(login.Seen(first, now.AddSeconds(4)) && login.Since(first) == now && !login.Seen(first, now.AddMinutes(5)) && login.Since(first) == now, "A session does not begin with the login, or moves.");
        check(login.Since(second) is null, "Another character has this session.");
        // The plugin is loaded again while the game runs.
        var again = new LoginTime(login.Kept); check(!again.Seen(first, now.AddHours(2)) && again.Since(first) == now && again.Kept == login.Kept, "Loading the plugin again began a new session.");
        again.LoggedIn(now.AddHours(3)); check(again.Since(first) == now && again.Seen(first, now.AddHours(3)) && again.Since(first) == now.AddHours(3), "The next login kept the old session.");
        check(again.Seen(second, now.AddHours(4)) && again.Since(second) == now.AddHours(4) && again.Since(first) is null, "Another character did not begin a session.");
        // Loaded for the first time in the middle of a session: only the time from here is known.
        var late = new LoginTime(); check(late.Seen(first, now) && late.Since(first) == now, "A running session was not noticed.");
        var back = new LoginTime(login.Kept); check(back.Seen(first, now.AddHours(-1)) && back.Since(first) == now.AddHours(-1), "A clock that was set back left a session in the future.");
        foreach (var wrong in new[] { "", "1", "a|b|c", "1|0|5", "99|991|638000000000000000", "1|991|-4", "1|991|9999999999999999999", "1|991|0", "1|2|3|4" }) check(new LoginTime(wrong).Kept is null, "Broken text became a session: " + wrong);

        var zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul"); HistoryRange R(DateTimeOffset? since) => MoneyPeriods.Range(MoneyPeriodPreset.ThisSession, now, zone, session: since);
        check(R(now.AddHours(-30)) == new HistoryRange(now.AddHours(-30).ToUniversalTime(), now.ToUniversalTime()), "A session is cut at midnight.");
        check(R(null) == MoneyPeriods.Range(MoneyPeriodPreset.Today, now, zone) && R(now) is { IsValid: true } && R(now.AddMinutes(1)).IsValid, "A session without a start, or just begun, is not valid.");
        check(MoneyPeriods.Follows(MoneyPeriodPreset.ThisSession) && (int)MoneyPeriodPreset.ThisSession == 8 && MoneyComparisonPeriods.From(R(now.AddHours(-2)), MoneyPeriodPreset.ThisSession, zone) is null, "A session changed a saved number or is compared with the time before it.");
    }
}
