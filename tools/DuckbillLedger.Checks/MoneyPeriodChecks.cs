using DuckbillLedger.Core;
using DuckbillLedger.Core.Ledger;

internal static class MoneyPeriodChecks
{
    public static void Run(Action<bool, string> check)
    {
        var kst = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var now = DateTimeOffset.Parse("2026-12-25T01:00:00+09:00");
        HistoryRange R(MoneyPeriodPreset period) => MoneyPeriods.Range(period, now, kst, 3);
        check(R(MoneyPeriodPreset.Today) == new HistoryRange(DateTimeOffset.Parse("2026-12-24T15:00:00Z"), now),
            "Today preset used UTC day instead of display calendar.");
        check(R(MoneyPeriodPreset.ThisWeek).FromUtc == DateTimeOffset.Parse("2026-12-20T15:00:00Z"), "Week preset did not start on local Monday.");
        check(R(MoneyPeriodPreset.ThisMonth).FromUtc == DateTimeOffset.Parse("2026-11-30T15:00:00Z"), "Month preset did not start at local month boundary.");
        check(R(MoneyPeriodPreset.PreviousMonth) == new HistoryRange(DateTimeOffset.Parse("2026-10-31T15:00:00Z"), DateTimeOffset.Parse("2026-11-30T15:00:00Z")),
            "Previous month became a rolling30day window.");
        check(R(MoneyPeriodPreset.Last7Days).ToUtc - R(MoneyPeriodPreset.Last7Days).FromUtc == TimeSpan.FromDays(7) &&
            R(MoneyPeriodPreset.Last30Days).ToUtc - R(MoneyPeriodPreset.Last30Days).FromUtc == TimeSpan.FromDays(30), "Rolling presets changed elapsed duration.");
        check(R(MoneyPeriodPreset.DefaultRecent) == HistoryRange.RecentMonths(now, 3), "Default recent preset changed existing calendar-month/offset contract.");
        check(R(MoneyPeriodPreset.AllTime) == new HistoryRange(DateTimeOffset.UnixEpoch, now), "All-records preset changed existing UTC lower bound.");
        var jan = MoneyPeriods.Range(MoneyPeriodPreset.PreviousMonth, DateTimeOffset.Parse("2027-01-01T00:00:00Z"), TimeZoneInfo.Utc);
        check(jan.FromUtc == DateTimeOffset.Parse("2026-12-01T00:00:00Z") && jan.ToUtc == DateTimeOffset.Parse("2027-01-01T00:00:00Z"), "January previous-month rollover lost year.");
        var leap = MoneyPeriods.Range(MoneyPeriodPreset.PreviousMonth, DateTimeOffset.Parse("2024-03-15T12:00:00Z"), TimeZoneInfo.Utc);
        check(leap.ToUtc - leap.FromUtc == TimeSpan.FromDays(29), "Leap-year February month boundaries were fixed28/30days.");
        var midnight = MoneyPeriods.Range(MoneyPeriodPreset.Today, DateTimeOffset.Parse("2027-01-01T00:00:00Z"), TimeZoneInfo.Utc);
        check(midnight.IsValid && midnight.ToUtc - midnight.FromUtc == TimeSpan.FromTicks(1), "Exact midnight current preset produced invalid empty range.");
        foreach (var (range, displayZone) in new[] { (midnight, TimeZoneInfo.Utc), (R(MoneyPeriodPreset.Last7Days), kst),
            (new HistoryRange(now.AddTicks(-17), now.AddTicks(29)), kst) })
        {
            check(HistoryRangeInput.TryParse(HistoryRangeInput.Format(range.FromUtc, displayZone), out var from) &&
                HistoryRangeInput.TryParse(HistoryRangeInput.Format(range.ToUtc, displayZone), out var to) &&
                new HistoryRange(from, to) == range, "Editing period text changed a precise half-open boundary.");
        }
        var firstRepeated = DateTimeOffset.Parse("2026-11-01T05:30:00.1234567Z");
        var secondRepeated = firstRepeated.AddHours(1);
        var firstText = HistoryRangeInput.Format(firstRepeated, ny);
        var secondText = HistoryRangeInput.Format(secondRepeated, ny);
        check(firstText != secondText && HistoryRangeInput.TryParse(firstText, out var firstParsed) && firstParsed == firstRepeated &&
            HistoryRangeInput.TryParse(secondText, out var secondParsed) && secondParsed == secondRepeated,
            "Date input collapsed the two occurrences of a repeated local time.");
        check(HistoryRangeInput.TryParse("2026-12-25 01:00:00", out var offsetFree) && offsetFree == new DateTimeOffset(2026, 12, 25, 1, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 25, 1, 0, 0))),
            "Existing offset-free local date input stopped parsing.");
        check(!HistoryRangeInput.TryParse("invalid boundary", out _), "Invalid date input was accepted.");
        check(MoneyPeriods.LocalBoundary(new(2026, 3, 9), ny) - MoneyPeriods.LocalBoundary(new(2026, 3, 8), ny) == TimeSpan.FromHours(23) &&
            MoneyPeriods.LocalBoundary(new(2026, 11, 2), ny) - MoneyPeriods.LocalBoundary(new(2026, 11, 1), ny) == TimeSpan.FromHours(25),
            "Calendar presets lost DST23/25hour local days.");
        var november = MoneyPeriods.Range(MoneyPeriodPreset.PreviousMonth, DateTimeOffset.Parse("2026-12-15T12:00:00Z"), ny);
        check(november.ToUtc - november.FromUtc == TimeSpan.FromDays(30) + TimeSpan.FromHours(1), "Previous month ignored its DST offset transition.");
        var start = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, 0, 0, 0), 5, 1);
        var end = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, 1, 0, 0), 10, 1);
        var zone = TimeZoneInfo.CreateCustomTimeZone("Synthetic midnight", TimeSpan.Zero, "Synthetic", "Synthetic", "Synthetic summer",
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new(2026, 1, 1), new(2026, 12, 31), TimeSpan.FromHours(1), start, end)]);
        check(zone.IsInvalidTime(new DateTime(2026, 5, 1)) && MoneyPeriods.LocalBoundary(new(2026, 5, 1), zone) == DateTimeOffset.Parse("2026-05-01T00:00:00Z"),
            "Invalid local midnight was not advanced to first valid minute.");
        check(zone.IsAmbiguousTime(new DateTime(2026, 10, 1)) && MoneyPeriods.LocalBoundary(new(2026, 10, 1), zone) == DateTimeOffset.Parse("2026-09-30T23:00:00Z"),
            "Ambiguous midnight did not choose first UTC occurrence.");
        check(Enum.GetValues<MoneyPeriodPreset>().All(p => R(p).IsValid && MoneyPeriods.Follows(p) == (p != MoneyPeriodPreset.PreviousMonth)) &&
            !MoneyPeriods.Follows((MoneyPeriodPreset)999), "Preset validity/current-versus-fixed semantics changed.");
        foreach (var action in new Action[] {
            () => MoneyPeriods.Range((MoneyPeriodPreset)999, now, kst),
            () => MoneyPeriods.Range(MoneyPeriodPreset.Today, now, kst, 0),
            () => MoneyPeriods.Range(MoneyPeriodPreset.DefaultRecent, now, kst, 121),
            () => MoneyPeriods.Range(MoneyPeriodPreset.Today, now, null!),
        })
        { try { action(); check(false, "Invalid period request accepted."); } catch (ArgumentException) { check(true, "Invalid period request rejected."); } }
    }
}
