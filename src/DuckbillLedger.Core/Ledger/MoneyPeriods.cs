namespace DuckbillLedger.Core.Ledger;

public enum MoneyPeriodPreset { DefaultRecent, Today, ThisWeek, ThisMonth, PreviousMonth, Last7Days, Last30Days, AllTime, ThisSession }

public static class MoneyPeriods
{
    public static bool Follows(MoneyPeriodPreset preset) => Enum.IsDefined(preset) && preset != MoneyPeriodPreset.PreviousMonth;

    public static HistoryRange Range(MoneyPeriodPreset preset, DateTimeOffset now, TimeZoneInfo zone, int defaultMonths = HistoryRange.DefaultMonths, DateTimeOffset? session = null)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (!Enum.IsDefined(preset)) throw new ArgumentOutOfRangeException(nameof(preset));
        if (defaultMonths is < 1 or > HistoryRange.MaxDefaultMonths) throw new ArgumentOutOfRangeException(nameof(defaultMonths));
        var utc = now.ToUniversalTime(); var local = TimeZoneInfo.ConvertTime(utc, zone);
        if (preset == MoneyPeriodPreset.DefaultRecent) return HistoryRange.RecentMonths(local, defaultMonths);
        if (preset == MoneyPeriodPreset.Last7Days) return new(utc.AddDays(-7), utc);
        if (preset == MoneyPeriodPreset.Last30Days) return new(utc.AddDays(-30), utc);
        if (preset == MoneyPeriodPreset.AllTime) return new(DateTimeOffset.UnixEpoch, utc);
        if (preset == MoneyPeriodPreset.ThisSession)
        {
            // Without a known login there is no such period. The day is then the nearest thing.
            if (session is not { } login) return Range(MoneyPeriodPreset.Today, now, zone, defaultMonths);
            var since = login.ToUniversalTime(); return new(since, utc > since ? utc : since.AddTicks(1));
        }
        var first = new DateTime(local.Year, local.Month, 1);
        if (preset == MoneyPeriodPreset.PreviousMonth)
            return new(LocalBoundary(first.AddMonths(-1), zone), LocalBoundary(first, zone));
        var day = preset switch
        {
            MoneyPeriodPreset.Today => local.Date,
            MoneyPeriodPreset.ThisWeek => local.Date.AddDays(-(((int)local.DayOfWeek + 6) % 7)),
            _ => first,
        };
        var start = LocalBoundary(day, zone);
        // At exact local midnight a current calendar interval still needs a valid
        // half-open range. One tick includes that boundary, never a fabricated balance.
        return new(start, utc > start ? utc : start.AddTicks(1));
    }

    public static DateTimeOffset LocalBoundary(DateTime date, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
        for (var i = 0; zone.IsInvalidTime(date); i++)
        { if (i >= 2880) throw new ArgumentException("Unsupported calendar transition."); date = date.AddMinutes(1); }
        if (zone.IsAmbiguousTime(date)) return new DateTimeOffset(date, zone.GetAmbiguousTimeOffsets(date).Max()).ToUniversalTime();
        return new(TimeZoneInfo.ConvertTimeToUtc(date, zone), TimeSpan.Zero);
    }
}
